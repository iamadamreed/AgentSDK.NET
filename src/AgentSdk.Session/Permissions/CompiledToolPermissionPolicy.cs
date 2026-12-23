using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Compiled fail-closed permission policy enforcing canonical tool capabilities,
/// workspace boundary containment, protected-path globs, read-only rules, and shell command constraints.
/// </summary>
public sealed class CompiledToolPermissionPolicy : IPermissionPolicy
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly string[] FilePathFieldNames =
    [
        "path",
        "file_path",
        "filePath",
        "target_file",
        "Path",
    ];

    private static readonly string[] ShellCommandFieldNames =
    [
        "command",
        "cmd",
        "CommandLine",
    ];

    private static readonly Regex MutatingShellCommandRegex = new(
        @"(^|[|;&\s])(rm|mv|cp|chmod|chown|touch|mkdir|rmdir|truncate|tee|dd|ln|unlink|wget|install|apt|apt-get|yum|dnf|brew|pip\s+install|npm\s+install|npm\s+ci|pnpm\s+install|yarn\s+add|dotnet\s+add|sed\s+-i|perl\s+-i|git\s+(commit|push|reset|checkout|clean|merge|rebase|apply|rm|mv|add|stash|cherry-pick|revert))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.ExplicitCapture,
        RegexTimeout);

    private static readonly Regex RedirectionRegex = new(
        @"(^|[^0-9>&])>>?(?!&)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.ExplicitCapture,
        RegexTimeout);

    private readonly HashSet<ToolCapability> _allowed;
    private readonly HashSet<ToolCapability> _denied;
    private readonly bool _readOnlyWorkspace;
    private readonly string _normalizedWorkingDir;
    private readonly string _workingDirWithSeparator;
    private readonly StringComparison _pathComparison;
    private readonly Regex[] _protectedPathRegexes;
    private readonly string[] _allowedShellPrefixes;
    private readonly Regex[] _deniedShellRegexes;
    private readonly IToolPolicyCompiler _compiler;
    private readonly AgentProviderId? _provider;

    /// <summary>
    /// Initializes a new instance of <see cref="CompiledToolPermissionPolicy"/>.
    /// </summary>
    /// <param name="policy">The canonical tool policy specification.</param>
    /// <param name="workingDirectory">The workspace root directory used for containment checks.</param>
    /// <param name="compiler">Optional tool policy compiler for mapping raw tool names.</param>
    /// <param name="provider">Optional provider identifier for provider-specific raw tool mapping.</param>
    public CompiledToolPermissionPolicy(
        ToolPolicySpec policy,
        string workingDirectory,
        IToolPolicyCompiler? compiler = null,
        AgentProviderId? provider = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        _compiler = compiler ?? new ToolPolicyCompiler();
        _provider = provider;
        _readOnlyWorkspace = policy.ReadOnlyWorkspace;
        _denied = [.. policy.Denied];
        if (_readOnlyWorkspace)
        {
            _denied.Add(ToolCapability.FileWrite);
        }

        _allowed = [];
        foreach (ToolCapability capability in policy.Allowed)
        {
            if (!_denied.Contains(capability))
            {
                _allowed.Add(capability);
            }
        }

        _normalizedWorkingDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        _workingDirWithSeparator = string.Concat(_normalizedWorkingDir, Path.DirectorySeparatorChar);
        _pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        _protectedPathRegexes = CompileGlobs(policy.ProtectedPaths);
        _allowedShellPrefixes = NormalizePrefixes(policy.AllowedShellPrefixes);
        _deniedShellRegexes = CompileShellPatterns(policy.DeniedShellPatterns);
    }

    /// <inheritdoc />
    public ValueTask<ToolPermissionDecision> EvaluateAsync(
        ToolPermissionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        CanonicalToolKind kind = request.CanonicalKind;
        if (kind == CanonicalToolKind.Unknown && _provider.HasValue)
        {
            kind = _compiler.MapRawToolName(_provider.Value, request.RawToolName);
        }

        ToolCapability? capability = _compiler.MapToCapability(kind);
        if (!capability.HasValue)
        {
            return ValueTask.FromResult(new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Fail-closed: unknown tool capability for '", request.RawToolName, "'.")));
        }

        ToolCapability cap = capability.Value;
        if (_denied.Contains(cap))
        {
            return ValueTask.FromResult(new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Capability '", cap.ToString(), "' is denied by policy.")));
        }

        if (!_allowed.Contains(cap))
        {
            return ValueTask.FromResult(new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Capability '", cap.ToString(), "' is not in the allowed policy list.")));
        }

        if (_readOnlyWorkspace && cap == ToolCapability.FileWrite)
        {
            return ValueTask.FromResult(new ToolPermissionDecision(
                Allowed: false,
                Reason: "Workspace is read-only; FileWrite is denied."));
        }

        if (cap is ToolCapability.FileRead or ToolCapability.FileSearch or ToolCapability.FileWrite)
        {
            return ValueTask.FromResult(EvaluateFileAccess(request.InputJson));
        }

        if (cap == ToolCapability.ShellExec)
        {
            return ValueTask.FromResult(EvaluateShellCommand(request.InputJson));
        }

        return ValueTask.FromResult(new ToolPermissionDecision(Allowed: true));
    }

    private ToolPermissionDecision EvaluateFileAccess(string inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return new ToolPermissionDecision(Allowed: true);
        }

        List<string> paths;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(inputJson);
            paths = ExtractStringFields(doc.RootElement, FilePathFieldNames);
        }
        catch (JsonException ex)
        {
            return new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Fail-closed: invalid JSON tool input (", ex.Message, ")."));
        }

        foreach (string rawPath in paths)
        {
            ToolPermissionDecision pathDecision = ValidatePath(rawPath);
            if (!pathDecision.Allowed)
            {
                return pathDecision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private ToolPermissionDecision ValidatePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new ToolPermissionDecision(Allowed: true);
        }

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(_normalizedWorkingDir, rawPath));
        }
        catch (ArgumentException ex)
        {
            return new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Invalid path '", rawPath, "': ", ex.Message));
        }

        bool isInsideWorkspace = string.Equals(candidate, _normalizedWorkingDir, _pathComparison)
            || candidate.StartsWith(_workingDirWithSeparator, _pathComparison);

        if (!isInsideWorkspace)
        {
            return new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Path '", rawPath, "' escapes working directory boundary."));
        }

        if (_protectedPathRegexes.Length > 0)
        {
            string relative = string.Equals(candidate, _normalizedWorkingDir, _pathComparison)
                ? string.Empty
                : Path.GetRelativePath(_normalizedWorkingDir, candidate).Replace('\\', '/');

            if (relative.Length > 0)
            {
                foreach (Regex regex in _protectedPathRegexes)
                {
                    try
                    {
                        if (regex.IsMatch(relative))
                        {
                            return new ToolPermissionDecision(
                                Allowed: false,
                                Reason: string.Concat("Path '", relative, "' matches a protected path pattern."));
                        }
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        return new ToolPermissionDecision(
                            Allowed: false,
                            Reason: "Fail-closed: protected path pattern evaluation timed out.");
                    }
                }
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private ToolPermissionDecision EvaluateShellCommand(string inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return _allowedShellPrefixes.Length > 0
                ? new ToolPermissionDecision(Allowed: false, Reason: "Missing shell command for allowlisted policy.")
                : new ToolPermissionDecision(Allowed: true);
        }

        List<string> commands;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(inputJson);
            commands = ExtractStringFields(doc.RootElement, ShellCommandFieldNames);
        }
        catch (JsonException ex)
        {
            return new ToolPermissionDecision(
                Allowed: false,
                Reason: string.Concat("Fail-closed: invalid JSON shell input (", ex.Message, ")."));
        }

        if (commands.Count == 0)
        {
            return _allowedShellPrefixes.Length > 0
                ? new ToolPermissionDecision(Allowed: false, Reason: "Missing shell command field for allowlisted policy.")
                : new ToolPermissionDecision(Allowed: true);
        }

        foreach (string command in commands)
        {
            ToolPermissionDecision cmdDecision = ValidateSingleShellCommand(command);
            if (!cmdDecision.Allowed)
            {
                return cmdDecision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private ToolPermissionDecision ValidateSingleShellCommand(string command)
    {
        string trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return _allowedShellPrefixes.Length > 0
                ? new ToolPermissionDecision(Allowed: false, Reason: "Empty shell command is not allowed.")
                : new ToolPermissionDecision(Allowed: true);
        }

        foreach (Regex deniedRegex in _deniedShellRegexes)
        {
            try
            {
                if (deniedRegex.IsMatch(trimmed))
                {
                    return new ToolPermissionDecision(
                        Allowed: false,
                        Reason: "Shell command matches a denied pattern.");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return new ToolPermissionDecision(
                    Allowed: false,
                    Reason: "Fail-closed: denied shell pattern evaluation timed out.");
            }
        }

        if (_readOnlyWorkspace && IsMutatingShellCommand(trimmed))
        {
            return new ToolPermissionDecision(
                Allowed: false,
                Reason: "Workspace is read-only; mutating shell command is denied.");
        }

        if (_allowedShellPrefixes.Length > 0)
        {
            if (ContainsUnquotedChainingOrSubstitution(trimmed))
            {
                return new ToolPermissionDecision(
                    Allowed: false,
                    Reason: "Shell command contains unquoted chaining or command substitution.");
            }

            if (!MatchesAllowedPrefix(trimmed))
            {
                return new ToolPermissionDecision(
                    Allowed: false,
                    Reason: "Shell command does not match any allowed shell prefix.");
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private bool MatchesAllowedPrefix(string trimmedCommand)
    {
        foreach (string prefix in _allowedShellPrefixes)
        {
            if (!trimmedCommand.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmedCommand.Length == prefix.Length
                || char.IsWhiteSpace(prefix[^1])
                || char.IsWhiteSpace(trimmedCommand[prefix.Length]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingShellCommand(string trimmedCommand)
    {
        try
        {
            string unquoted = StripQuotedSegments(trimmedCommand);
            if (RedirectionRegex.IsMatch(unquoted))
            {
                return true;
            }

            return MutatingShellCommandRegex.IsMatch(unquoted);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static string StripQuotedSegments(string command)
    {
        StringBuilder sb = new(command.Length);
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (escaped)
            {
                escaped = false;
                if (!inSingle && !inDouble)
                {
                    sb.Append(c);
                }

                continue;
            }

            if (c == '\\' && !inSingle)
            {
                escaped = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                continue;
            }

            if (!inSingle && !inDouble)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool ContainsUnquotedChainingOrSubstitution(string command)
    {
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (AdvanceQuoteState(c, ref inSingle, ref inDouble, ref escaped))
            {
                continue;
            }

            if (inSingle)
            {
                continue;
            }

            // Command substitution is active both outside quotes and inside double quotes.
            if (c == '`' || (c == '$' && i + 1 < command.Length && command[i + 1] == '('))
            {
                return true;
            }

            if (!inDouble && IsUnquotedChainingChar(command, i, c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AdvanceQuoteState(char c, ref bool inSingle, ref bool inDouble, ref bool escaped)
    {
        if (escaped)
        {
            escaped = false;
            return true;
        }

        if (c == '\\' && !inSingle)
        {
            escaped = true;
            return true;
        }

        if (c == '\'' && !inDouble)
        {
            inSingle = !inSingle;
            return true;
        }

        if (c == '"' && !inSingle)
        {
            inDouble = !inDouble;
            return true;
        }

        return false;
    }

    private static bool IsUnquotedChainingChar(string command, int index, char c) =>
        c is ';' or '|' or '\n' or '\r'
        || (c == '&' && index + 1 < command.Length && command[index + 1] == '&');

    private static List<string> ExtractStringFields(JsonElement root, string[] fieldNames)
    {
        List<string> values = [];
        if (root.ValueKind != JsonValueKind.Object)
        {
            return values;
        }

        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            foreach (string fieldName in fieldNames)
            {
                if (string.Equals(property.Name, fieldName, StringComparison.Ordinal))
                {
                    string? str = property.Value.GetString();
                    if (str is not null)
                    {
                        values.Add(str);
                    }

                    break;
                }
            }
        }

        return values;
    }

    private Regex[] CompileGlobs(IReadOnlyList<string> globs)
    {
        List<Regex> regexes = new(globs.Count);
        RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        if (_pathComparison == StringComparison.OrdinalIgnoreCase)
        {
            options |= RegexOptions.IgnoreCase;
        }

        foreach (string rawGlob in globs)
        {
            if (string.IsNullOrWhiteSpace(rawGlob))
            {
                continue;
            }

            string normalized = rawGlob.Trim().Replace('\\', '/');
            if (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized[2..];
            }

            string regexPattern = GlobToRegex(normalized);
            regexes.Add(new Regex(regexPattern, options, RegexTimeout));
        }

        return [.. regexes];
    }

    private static string GlobToRegex(string glob)
    {
        StringBuilder sb = new(glob.Length * 2 + 4);
        sb.Append('^');

        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return sb.ToString();
    }

    private static Regex[] CompileShellPatterns(IReadOnlyList<string> patterns)
    {
        List<Regex> regexes = new(patterns.Count);
        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            regexes.Add(new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.ExplicitCapture,
                RegexTimeout));
        }

        return [.. regexes];
    }

    private static string[] NormalizePrefixes(IReadOnlyList<string> prefixes)
    {
        List<string> normalized = new(prefixes.Count);
        foreach (string prefix in prefixes)
        {
            if (!string.IsNullOrWhiteSpace(prefix))
            {
                normalized.Add(prefix.TrimStart());
            }
        }

        return [.. normalized];
    }
}
