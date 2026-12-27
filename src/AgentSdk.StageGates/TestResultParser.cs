using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentSdk.StageGates;

/// <summary>
/// Parses structured test results from TRX XML, MTP/TUnit/VSTest text summaries,
/// and <c>go test -json</c> action streams using AOT-safe parsers.
/// </summary>
internal static partial class TestResultParser
{
    public static TestResultSummary? TryParse(string stdout, string stderr, string? trxContent)
    {
        if (!string.IsNullOrWhiteSpace(trxContent))
        {
            TestResultSummary? fromTrx = TryParseTrxXml(trxContent);
            if (fromTrx is not null)
            {
                return fromTrx;
            }
        }

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            TestResultSummary? inlineTrx = TryParseInlineTrx(stdout);
            if (inlineTrx is not null)
            {
                return inlineTrx;
            }

            TestResultSummary? goJson = TryParseGoTestJson(stdout);
            if (goJson is not null)
            {
                return goJson;
            }
        }

        TestResultSummary? textSummary = TryParseTextSummary(stdout);
        if (textSummary is not null)
        {
            return textSummary;
        }

        return TryParseTextSummary(stderr);
    }

    public static bool IsTestCommand(string executablePath, IReadOnlyList<string> arguments)
    {
        string exe = Path.GetFileNameWithoutExtension(executablePath);
        if (exe.Equals("pytest", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("vitest", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("jest", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("mocha", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (exe.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("go", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("cargo", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("npm", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("pnpm", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("yarn", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string arg in arguments)
            {
                if (arg.Equals("test", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static TestResultSummary? TryParseInlineTrx(string stdout)
    {
        int start = stdout.IndexOf("<TestRun", StringComparison.Ordinal);
        if (start < 0)
        {
            start = stdout.IndexOf("<Counters", StringComparison.Ordinal);
        }

        if (start < 0)
        {
            return null;
        }

        return TryParseTrxXml(stdout[start..]);
    }

    public static TestResultSummary? TryParseTrxXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        XmlReaderSettings settings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        try
        {
            using StringReader stringReader = new(xml);
            using XmlReader reader = XmlReader.Create(stringReader, settings);
            return ReadTrxNodes(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static TestResultSummary? ReadTrxNodes(XmlReader reader)
    {
        bool foundCounters = false;
        int total = 0;
        int executed = 0;
        int passed = 0;
        int failed = 0;
        int notExecuted = 0;
        List<string> skippedNames = [];
        List<string> failedNames = [];

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (string.Equals(reader.LocalName, "Counters", StringComparison.Ordinal))
            {
                foundCounters = true;
                total = ReadIntAttr(reader, "total");
                executed = ReadIntAttr(reader, "executed");
                passed = ReadIntAttr(reader, "passed");
                failed = ReadIntAttr(reader, "failed")
                    + ReadIntAttr(reader, "error")
                    + ReadIntAttr(reader, "timeout")
                    + ReadIntAttr(reader, "aborted");
                notExecuted = ReadIntAttr(reader, "notExecuted");
            }
            else if (string.Equals(reader.LocalName, "UnitTestResult", StringComparison.Ordinal))
            {
                CollectTrxUnitTestResult(reader, skippedNames, failedNames);
            }
        }

        if (!foundCounters)
        {
            return null;
        }

        int skipped = Math.Max(notExecuted, skippedNames.Count);
        return new TestResultSummary("trx", total, executed, passed, failed, skipped, skippedNames, failedNames);
    }

    private static void CollectTrxUnitTestResult(
        XmlReader reader,
        List<string> skippedNames,
        List<string> failedNames)
    {
        string? outcome = reader.GetAttribute("outcome");
        string? testName = reader.GetAttribute("testName");
        if (string.IsNullOrWhiteSpace(outcome) || string.IsNullOrWhiteSpace(testName))
        {
            return;
        }

        if (outcome.Equals("NotExecuted", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Skipped", StringComparison.OrdinalIgnoreCase))
        {
            skippedNames.Add(testName);
        }
        else if (outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Timeout", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Aborted", StringComparison.OrdinalIgnoreCase))
        {
            failedNames.Add(testName);
        }
    }

    private static int ReadIntAttr(XmlReader reader, string name)
    {
        string? raw = reader.GetAttribute(name);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= 0
            ? value
            : 0;
    }

    public static TestResultSummary? TryParseGoTestJson(string text)
    {
        int passed = 0;
        int failed = 0;
        int testSkipped = 0;
        bool sawAction = false;
        List<string> skippedNames = [];
        List<string> failedNames = [];
        HashSet<string> packagesWithTestSkips = new(StringComparer.Ordinal);
        List<string> skippedPackages = [];

        foreach (ReadOnlySpan<char> rawLine in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> trimmed = rawLine.Trim();
            if (trimmed.IsEmpty || trimmed[0] != '{')
            {
                continue;
            }

            GoTestJsonEvent? evt = TryDeserializeGoEvent(trimmed);
            if (evt is null || string.IsNullOrWhiteSpace(evt.Action))
            {
                continue;
            }

            sawAction = true;
            RecordGoEvent(evt, ref passed, ref failed, ref testSkipped, skippedNames, failedNames, packagesWithTestSkips, skippedPackages);
        }

        if (!sawAction)
        {
            return null;
        }

        int pkgSkips = 0;
        foreach (string pkg in skippedPackages)
        {
            if (!packagesWithTestSkips.Contains(pkg))
            {
                pkgSkips++;
                skippedNames.Add(pkg);
            }
        }

        int executed = passed + failed;
        int skipped = testSkipped + pkgSkips;
        return new TestResultSummary("go-test-json", executed + skipped, executed, passed, failed, skipped, skippedNames, failedNames);
    }

    private static void RecordGoEvent(
        GoTestJsonEvent evt,
        ref int passed,
        ref int failed,
        ref int testSkipped,
        List<string> skippedNames,
        List<string> failedNames,
        HashSet<string> packagesWithTestSkips,
        List<string> skippedPackages)
    {
        string action = evt.Action!;
        bool isTestLevel = !string.IsNullOrWhiteSpace(evt.Test);
        string packageName = evt.Package ?? string.Empty;
        string displayName = isTestLevel && packageName.Length > 0
            ? $"{packageName}.{evt.Test}"
            : isTestLevel ? evt.Test! : packageName;

        if (isTestLevel)
        {
            if (action.Equals("pass", StringComparison.OrdinalIgnoreCase))
            {
                passed++;
            }
            else if (action.Equals("fail", StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                failedNames.Add(displayName);
            }
            else if (action.Equals("skip", StringComparison.OrdinalIgnoreCase))
            {
                testSkipped++;
                if (packageName.Length > 0)
                {
                    packagesWithTestSkips.Add(packageName);
                }

                skippedNames.Add(displayName);
            }
        }
        else if (action.Equals("skip", StringComparison.OrdinalIgnoreCase) && packageName.Length > 0)
        {
            skippedPackages.Add(packageName);
        }
    }

    private static GoTestJsonEvent? TryDeserializeGoEvent(ReadOnlySpan<char> line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, StageGatesJsonContext.Default.GoTestJsonEvent);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static TestResultSummary? TryParseTextSummary(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        Match vstest = VsTestSummaryRegex().Match(text);
        if (vstest.Success)
        {
            int failed = ParseGroup(vstest, "failed");
            int passed = ParseGroup(vstest, "passed");
            int skipped = ParseGroup(vstest, "skipped");
            int total = ParseGroup(vstest, "total");
            return new TestResultSummary("vstest", total, passed + failed, passed, failed, skipped, CollectSkippedTextNames(text), []);
        }

        return TryParseMtpSummaryLines(text);
    }

    private static TestResultSummary? TryParseMtpSummaryLines(string text)
    {
        int? total = null;
        int? failed = null;
        int? succeeded = null;
        int? skipped = null;

        foreach (ReadOnlySpan<char> rawLine in text.AsSpan().EnumerateLines())
        {
            if (!TryParseMtpCounterLine(rawLine.Trim(), out ReadOnlySpan<char> key, out int value))
            {
                continue;
            }

            if (key.Equals("total", StringComparison.OrdinalIgnoreCase)
                || key.Equals("total tests", StringComparison.OrdinalIgnoreCase))
            {
                total = value;
            }
            else if (key.Equals("failed", StringComparison.OrdinalIgnoreCase))
            {
                failed = value;
            }
            else if (key.Equals("succeeded", StringComparison.OrdinalIgnoreCase)
                || key.Equals("passed", StringComparison.OrdinalIgnoreCase))
            {
                succeeded = value;
            }
            else if (key.Equals("skipped", StringComparison.OrdinalIgnoreCase))
            {
                skipped = value;
            }
        }

        if (total is null && failed is null && succeeded is null && skipped is null)
        {
            return null;
        }

        int finalPassed = succeeded ?? 0;
        int finalFailed = failed ?? 0;
        int finalSkipped = skipped ?? 0;
        int finalExecuted = finalPassed + finalFailed;
        int finalTotal = total ?? (finalExecuted + finalSkipped);

        return new TestResultSummary("mtp", finalTotal, finalExecuted, finalPassed, finalFailed, finalSkipped, CollectSkippedTextNames(text), []);
    }

    private static bool TryParseMtpCounterLine(
        ReadOnlySpan<char> trimmed,
        out ReadOnlySpan<char> key,
        out int value)
    {
        key = default;
        value = 0;
        int colon = trimmed.IndexOf(':');
        if (colon <= 0 || colon + 1 >= trimmed.Length)
        {
            return false;
        }

        ReadOnlySpan<char> afterColon = trimmed[(colon + 1)..].TrimStart();
        int digitEnd = 0;
        while (digitEnd < afterColon.Length && char.IsAsciiDigit(afterColon[digitEnd]))
        {
            digitEnd++;
        }

        if (digitEnd == 0
            || (digitEnd < afterColon.Length && char.IsLetterOrDigit(afterColon[digitEnd]))
            || !int.TryParse(afterColon[..digitEnd], NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        key = trimmed[..colon].TrimEnd();
        return true;
    }

    private static List<string> CollectSkippedTextNames(string text)
    {
        List<string> skipped = [];
        foreach (ReadOnlySpan<char> rawLine in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> trimmed = rawLine.Trim();
            if (!trimmed.StartsWith("Skipped", StringComparison.Ordinal) || trimmed.Length < 10)
            {
                continue;
            }

            int idx = "Skipped".Length;
            while (idx < trimmed.Length && trimmed[idx] is ' ' or '\t')
            {
                idx++;
            }

            if (idx == "Skipped".Length || idx >= trimmed.Length)
            {
                continue;
            }

            ReadOnlySpan<char> name = trimmed[idx..];
            if (name[0] == ':' || name.Length < 2 || name.Length > 201)
            {
                continue;
            }

            skipped.Add(name.TrimEnd().ToString());
        }

        return skipped;
    }

    private static int ParseGroup(Match match, string groupName) =>
        int.TryParse(match.Groups[groupName].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= 0
            ? value
            : 0;

    [GeneratedRegex(
        @"(?:Passed|Failed|Skipped)!\s*-\s*Failed:\s*(?<failed>\d+),\s*Passed:\s*(?<passed>\d+),\s*Skipped:\s*(?<skipped>\d+),\s*Total:\s*(?<total>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex VsTestSummaryRegex();
}
