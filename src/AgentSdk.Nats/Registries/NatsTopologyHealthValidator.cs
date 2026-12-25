using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSdk.Nats.Registries;

/// <summary>
/// Validates JetStream stream mirror/source <c>Active</c> status and lag thresholds as well as
/// durable NATS server configuration guardrails (<c>compression: off</c>, <c>write_deadline: "120s"</c>,
/// <c>sync_interval: always</c>, and quoted durations).
/// </summary>
public static partial class NatsTopologyHealthValidator
{
    private const string CompressionKey = "compression";
    private const string WriteDeadlineKey = "write_deadline";
    private const string SyncIntervalKey = "sync_interval";
    private const string ExpectedCompression = "off";
    private const string ExpectedSyncInterval = "always";
    private static readonly TimeSpan MinimumWriteDeadline = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Evaluates mirror and source <c>Active</c> status, error states, and message lag on <paramref name="streamInfo"/>.
    /// </summary>
    /// <param name="streamInfo">JetStream stream metadata to validate.</param>
    /// <param name="maxLag">Maximum permitted message lag per mirror or source link (default: 0).</param>
    /// <param name="maxInactiveDuration">Optional maximum permitted time since last activity.</param>
    /// <param name="requireReplication">When <see langword="true"/>, fails if the stream has neither a mirror nor sources.</param>
    /// <returns>The aggregated <see cref="TopologyHealthReport"/>.</returns>
    public static TopologyHealthReport ValidateStreamInfo(
        StreamInfo streamInfo,
        long maxLag = 0,
        TimeSpan? maxInactiveDuration = null,
        bool requireReplication = false)
    {
        ArgumentNullException.ThrowIfNull(streamInfo);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLag);
        if (maxInactiveDuration is { } inactive && inactive < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxInactiveDuration),
                inactive,
                "Maximum inactive duration must not be negative.");
        }

        string target = string.IsNullOrWhiteSpace(streamInfo.Config.Name) ? "unknown" : streamInfo.Config.Name;
        List<string> issues = [];
        int checkedSources = 0;
        long maxObservedLag = 0;

        if (streamInfo.Mirror is not null)
        {
            checkedSources++;
            EvaluateSource("mirror", streamInfo.Mirror, maxLag, maxInactiveDuration, issues, ref maxObservedLag);
        }

        if (streamInfo.Sources is not null)
        {
            foreach (StreamSourceInfo source in streamInfo.Sources)
            {
                checkedSources++;
                EvaluateSource("source", source, maxLag, maxInactiveDuration, issues, ref maxObservedLag);
            }
        }

        if (requireReplication && checkedSources == 0)
        {
            issues.Add($"Stream '{target}' has neither a mirror nor any sources configured.");
        }

        return issues.Count == 0
            ? TopologyHealthReport.Healthy(target, checkedSources, maxObservedLag)
            : TopologyHealthReport.Unhealthy(target, issues, checkedSources, maxObservedLag);
    }

    /// <summary>
    /// Fetches <paramref name="streamName"/> from JetStream and validates its mirror/source health.
    /// </summary>
    /// <param name="jetStream">JetStream context.</param>
    /// <param name="streamName">Name of the stream to inspect.</param>
    /// <param name="maxLag">Maximum permitted message lag per mirror or source link.</param>
    /// <param name="maxInactiveDuration">Optional maximum permitted time since last activity.</param>
    /// <param name="requireReplication">When <see langword="true"/>, fails if the stream has neither a mirror nor sources.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<TopologyHealthReport> ValidateStreamAsync(
        INatsJSContext jetStream,
        string streamName,
        long maxLag = 0,
        TimeSpan? maxInactiveDuration = null,
        bool requireReplication = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jetStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);

        try
        {
            INatsJSStream stream = await jetStream
                .GetStreamAsync(streamName, request: null, ct)
                .ConfigureAwait(false);
            return ValidateStreamInfo(stream.Info, maxLag, maxInactiveDuration, requireReplication);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 404)
        {
            return TopologyHealthReport.Unhealthy(
                streamName,
                [$"Stream '{streamName}' was not found (HTTP {ex.Error.Code})."]);
        }
    }

    /// <summary>
    /// Validates NATS server configuration text against durable fabric guardrails:
    /// <c>compression: off</c>, <c>write_deadline: "120s"</c> (or longer), <c>sync_interval: always</c>,
    /// and quoted duration literals.
    /// </summary>
    /// <param name="configText">Raw <c>nats-server.conf</c> content.</param>
    /// <param name="target">Logical target label reported in <see cref="TopologyHealthReport.Target"/>.</param>
    /// <returns>The validation report listing all violations found.</returns>
    public static TopologyHealthReport ValidateServerConfig(string configText, string target = "nats-server.conf")
    {
        ArgumentNullException.ThrowIfNull(configText);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        List<(string Key, string RawValue)> entries = ParseConfigEntries(configText);
        Dictionary<string, string> settings = new(StringComparer.OrdinalIgnoreCase);
        List<string> issues = [];

        foreach ((string key, string rawValue) in entries)
        {
            settings[key] = rawValue;
            ValidateQuotedDuration(key, rawValue, issues);
        }

        ValidateRequiredToken(settings, CompressionKey, ExpectedCompression, issues);
        ValidateWriteDeadline(settings, issues);
        ValidateRequiredToken(settings, SyncIntervalKey, ExpectedSyncInterval, issues);

        return issues.Count == 0
            ? TopologyHealthReport.Healthy(target)
            : TopologyHealthReport.Unhealthy(target, issues);
    }

    /// <summary>
    /// Aggregates multiple <see cref="TopologyHealthReport"/> results into a single verdict.
    /// </summary>
    /// <param name="target">Logical aggregate target name.</param>
    /// <param name="reports">Individual reports to combine.</param>
    public static TopologyHealthReport Combine(string target, IReadOnlyList<TopologyHealthReport> reports)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(reports);

        List<string> issues = [];
        int checkedSources = 0;
        long maxObservedLag = 0;

        foreach (TopologyHealthReport report in reports)
        {
            checkedSources += report.CheckedSources;
            if (report.MaxObservedLag > maxObservedLag)
            {
                maxObservedLag = report.MaxObservedLag;
            }

            foreach (string issue in report.Issues)
            {
                issues.Add($"[{report.Target}] {issue}");
            }
        }

        return issues.Count == 0
            ? TopologyHealthReport.Healthy(target, checkedSources, maxObservedLag)
            : TopologyHealthReport.Unhealthy(target, issues, checkedSources, maxObservedLag);
    }

    private static void EvaluateSource(
        string role,
        StreamSourceInfo source,
        long maxLag,
        TimeSpan? maxInactiveDuration,
        List<string> issues,
        ref long maxObservedLag)
    {
        if (source.Error is not null)
        {
            issues.Add(
                $"{role} '{source.Name}' reported error HTTP {source.Error.Code} " +
                $"(err_code={source.Error.ErrCode}): {source.Error.Description}.");
        }

        if (source.Active is null)
        {
            issues.Add($"{role} '{source.Name}' is not active (active is null).");
        }
        else if (source.Active.Value < TimeSpan.Zero)
        {
            issues.Add($"{role} '{source.Name}' reported negative active duration ({source.Active.Value}).");
        }
        else if (maxInactiveDuration.HasValue && source.Active.Value > maxInactiveDuration.Value)
        {
            issues.Add(
                $"{role} '{source.Name}' last active duration {source.Active.Value} exceeds " +
                $"threshold {maxInactiveDuration.Value}.");
        }

        if (source.Lag > maxObservedLag)
        {
            maxObservedLag = source.Lag;
        }

        if (source.Lag > maxLag)
        {
            issues.Add($"{role} '{source.Name}' lag {source.Lag} exceeds maximum allowed lag {maxLag}.");
        }
    }

    private static void ValidateRequiredToken(
        Dictionary<string, string> settings,
        string key,
        string expectedValue,
        List<string> issues)
    {
        if (!settings.TryGetValue(key, out string? rawValue))
        {
            issues.Add($"Missing required '{key}: {expectedValue}' setting.");
            return;
        }

        string unquoted = Unquote(rawValue);
        if (!string.Equals(unquoted, expectedValue, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add($"Expected '{key}: {expectedValue}', found '{rawValue}'.");
        }
    }

    private static void ValidateWriteDeadline(Dictionary<string, string> settings, List<string> issues)
    {
        if (!settings.TryGetValue(WriteDeadlineKey, out string? rawValue))
        {
            issues.Add($"Missing required '{WriteDeadlineKey}: \"120s\"' setting.");
            return;
        }

        string unquoted = Unquote(rawValue);
        if (!TryParseGoDuration(unquoted, out TimeSpan parsed))
        {
            issues.Add($"Setting '{WriteDeadlineKey}' has invalid duration '{rawValue}'.");
            return;
        }

        if (parsed < MinimumWriteDeadline)
        {
            issues.Add(
                $"Setting '{WriteDeadlineKey}' must be at least 120s (found {parsed.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s).");
        }
    }

    private static void ValidateQuotedDuration(string key, string rawValue, List<string> issues)
    {
        if (IsQuoted(rawValue))
        {
            return;
        }

        bool looksLikeDuration = BareDurationRegex().IsMatch(rawValue);
        bool isStrictDurationKey = IsDurationSettingKey(key)
            && !string.Equals(key, SyncIntervalKey, StringComparison.OrdinalIgnoreCase);
        if (isStrictDurationKey || looksLikeDuration)
        {
            issues.Add($"Duration setting '{key}' must be quoted (found unquoted '{rawValue}').");
        }
    }

    private static bool IsDurationSettingKey(string key) =>
        key.EndsWith("_interval", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_deadline", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_timeout", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_wait", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_ttl", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_window", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_age", StringComparison.OrdinalIgnoreCase);

    private static List<(string Key, string RawValue)> ParseConfigEntries(string configText)
    {
        List<(string Key, string RawValue)> entries = [];
        foreach (string statement in SplitStatements(configText))
        {
            int separatorIndex = FindKeyValueSeparator(statement);
            if (separatorIndex <= 0)
            {
                continue;
            }

            string key = statement[..separatorIndex].Trim();
            string rawValue = statement[(separatorIndex + 1)..].Trim();
            if (key.Length == 0 || rawValue.Length == 0 || key.Contains(' ', StringComparison.Ordinal))
            {
                continue;
            }

            entries.Add((key, rawValue));
        }

        return entries;
    }

    private static List<string> SplitStatements(string configText)
    {
        List<string> statements = [];
        StringBuilder current = new();
        bool inDouble = false;
        bool inSingle = false;

        for (int i = 0; i < configText.Length; i++)
        {
            char ch = configText[i];
            if (ch == '\\' && (inDouble || inSingle) && i + 1 < configText.Length)
            {
                current.Append(ch);
                current.Append(configText[++i]);
                continue;
            }

            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
                current.Append(ch);
                continue;
            }

            if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                current.Append(ch);
                continue;
            }

            if (!inDouble && !inSingle && IsCommentStart(configText, i))
            {
                FlushStatement(current, statements);
                while (i < configText.Length && configText[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (!inDouble && !inSingle && ch is '\r' or '\n' or ';' or '{' or '}' or '[' or ']')
            {
                FlushStatement(current, statements);
                continue;
            }

            current.Append(ch);
        }

        FlushStatement(current, statements);
        return statements;
    }

    private static bool IsCommentStart(string text, int index) =>
        text[index] == '#' || (text[index] == '/' && index + 1 < text.Length && text[index + 1] == '/');

    private static void FlushStatement(StringBuilder current, List<string> statements)
    {
        if (current.Length == 0)
        {
            return;
        }

        string trimmed = current.ToString().Trim();
        current.Clear();
        if (trimmed.Length > 0)
        {
            statements.Add(trimmed);
        }
    }

    private static int FindKeyValueSeparator(string statement)
    {
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < statement.Length; i++)
        {
            char ch = statement[i];
            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (!inDouble && !inSingle && ch is ':' or '=')
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsQuoted(string value) =>
        value.Length >= 2
        && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''));

    private static string Unquote(string value) => IsQuoted(value) ? value[1..^1] : value;

    private static bool TryParseGoDuration(string input, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        MatchCollection matches = DurationPartRegex().Matches(input.Trim());
        if (matches.Count == 0)
        {
            return false;
        }

        int consumed = 0;
        double totalMilliseconds = 0;
        foreach (Match match in matches)
        {
            if (match.Index != consumed)
            {
                return false;
            }

            consumed += match.Length;
            if (!double.TryParse(match.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
            {
                return false;
            }

            totalMilliseconds += match.Groups["unit"].Value switch
            {
                "ns" => amount / 1_000_000.0,
                "us" or "µs" => amount / 1_000.0,
                "ms" => amount,
                "s" => amount * 1_000.0,
                "m" => amount * 60_000.0,
                "h" => amount * 3_600_000.0,
                "d" => amount * 86_400_000.0,
                _ => double.NaN,
            };
        }

        if (consumed != input.Trim().Length || !double.IsFinite(totalMilliseconds) || totalMilliseconds < 0)
        {
            return false;
        }

        result = TimeSpan.FromMilliseconds(totalMilliseconds);
        return true;
    }

    [GeneratedRegex(@"^(?:\d+(?:\.\d+)?(?:ns|us|µs|ms|s|m|h|d))+$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BareDurationRegex();

    [GeneratedRegex(@"(?<num>\d+(?:\.\d+)?)(?<unit>ns|us|µs|ms|s|m|h|d)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DurationPartRegex();
}
