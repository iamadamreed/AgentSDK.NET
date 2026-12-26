using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using AgentSdk.Abstractions.Harness;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Inspects shell commands against denied regexes, container runtime sockets, chaining/substitution syntax,
/// read-only mutation heuristics, and allowlisted prefixes.
/// </summary>
internal sealed partial class ShellCommandInspector
{
    private const int MaxShellInspectionDepth = 8;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly FrozenSet<string> MutatingSingleCommands = FrozenSet.ToFrozenSet(
        [
            "rm", "mv", "cp", "chmod", "chown", "touch", "mkdir", "rmdir", "truncate",
            "tee", "dd", "ln", "unlink", "wget", "install", "apt", "apt-get", "yum",
            "dnf", "brew",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> MutatingGitSubcommands = FrozenSet.ToFrozenSet(
        [
            "commit", "push", "reset", "checkout", "clean", "merge", "rebase", "apply",
            "rm", "mv", "add", "stash", "cherry-pick", "revert",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ShellInterpreters = FrozenSet.ToFrozenSet(
        ["sh", "bash", "zsh"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> CodeInterpreters = FrozenSet.ToFrozenSet(
        ["python", "python3", "node"],
        StringComparer.OrdinalIgnoreCase);

    private readonly bool _readOnlyWorkspace;
    private readonly bool _allowContainerRuntimeSockets;
    private readonly string[] _allowedShellPrefixes;
    private readonly Regex[] _deniedShellRegexes;

    public ShellCommandInspector(
        bool readOnlyWorkspace,
        bool allowContainerRuntimeSockets,
        IReadOnlyList<string> allowedShellPrefixes,
        IReadOnlyList<string> deniedShellPatterns)
    {
        _readOnlyWorkspace = readOnlyWorkspace;
        _allowContainerRuntimeSockets = allowContainerRuntimeSockets;
        _allowedShellPrefixes = NormalizePrefixes(allowedShellPrefixes);
        _deniedShellRegexes = CompileShellPatterns(deniedShellPatterns);
    }

    public bool HasAllowlist => _allowedShellPrefixes.Length > 0;

    public ToolPermissionDecision ValidateCommand(string command)
    {
        string trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return _allowedShellPrefixes.Length > 0
                ? Deny("Empty shell command is not allowed.")
                : new ToolPermissionDecision(Allowed: true);
        }

        foreach (Regex deniedRegex in _deniedShellRegexes)
        {
            try
            {
                if (deniedRegex.IsMatch(trimmed))
                {
                    return Deny("Shell command matches a denied pattern.");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return Deny("Fail-closed: denied shell pattern evaluation timed out.");
            }
        }

        ToolPermissionDecision? socketDecision = CheckDeniedContainerSocketInShell(trimmed);
        if (socketDecision is not null)
        {
            return socketDecision;
        }

        if ((_readOnlyWorkspace || _allowedShellPrefixes.Length > 0)
            && ContainsUnquotedChainingOrSubstitution(trimmed))
        {
            return Deny("Shell command contains unquoted chaining, redirection, or command substitution.");
        }

        if (_readOnlyWorkspace && IsMutatingShellCommand(trimmed, depth: 0))
        {
            return Deny("Workspace is read-only; mutating shell command is denied.");
        }

        if (_allowedShellPrefixes.Length > 0 && !MatchesAllowedPrefix(trimmed))
        {
            return Deny("Shell command does not match any allowed shell prefix.");
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private ToolPermissionDecision? CheckDeniedContainerSocketInShell(string trimmedCommand)
    {
        if (_allowContainerRuntimeSockets)
        {
            return null;
        }

        try
        {
            return ContainerRuntimeSocketRegex().IsMatch(trimmedCommand)
                ? Deny("Shell command references a denied container runtime socket.")
                : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return Deny("Fail-closed: container runtime socket check timed out.");
        }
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

    private static bool IsMutatingShellCommand(string trimmedCommand, int depth)
    {
        if (depth > MaxShellInspectionDepth)
        {
            return true;
        }

        try
        {
            List<ShellToken> tokens = TokenizeShellCommand(trimmedCommand);
            return tokens.Count > 0 && HasMutatingInvocation(tokens, depth);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool HasMutatingInvocation(List<ShellToken> tokens, int depth)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            ShellToken token = tokens[i];
            if (token.WasQuoted)
            {
                continue;
            }

            string cmdName = StripLeadingCommandPath(token.Value);
            if (MutatingSingleCommands.Contains(cmdName)
                || IsMutatingCompositeCommand(tokens, i, cmdName)
                || IsMutatingInterpreterPayload(tokens, i, cmdName, depth))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingCompositeCommand(List<ShellToken> tokens, int index, string cmdName)
    {
        if (index + 1 >= tokens.Count)
        {
            return false;
        }

        string next = tokens[index + 1].Value;
        return (cmdName.Equals("pip", StringComparison.OrdinalIgnoreCase) && next.Equals("install", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("npm", StringComparison.OrdinalIgnoreCase) && (next.Equals("install", StringComparison.OrdinalIgnoreCase) || next.Equals("ci", StringComparison.OrdinalIgnoreCase)))
            || (cmdName.Equals("pnpm", StringComparison.OrdinalIgnoreCase) && next.Equals("install", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("yarn", StringComparison.OrdinalIgnoreCase) && next.Equals("add", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) && next.Equals("add", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("sed", StringComparison.OrdinalIgnoreCase) && next.StartsWith("-i", StringComparison.Ordinal))
            || (cmdName.Equals("perl", StringComparison.OrdinalIgnoreCase) && next.StartsWith("-i", StringComparison.Ordinal))
            || (cmdName.Equals("git", StringComparison.OrdinalIgnoreCase) && MutatingGitSubcommands.Contains(next));
    }

    private static bool IsMutatingInterpreterPayload(List<ShellToken> tokens, int index, string cmdName, int depth)
    {
        bool isShell = ShellInterpreters.Contains(cmdName);
        bool isCode = CodeInterpreters.Contains(cmdName);
        if (!isShell && !isCode)
        {
            return false;
        }

        for (int j = index + 1; j < tokens.Count - 1; j++)
        {
            string flag = tokens[j].Value;
            bool isEvalFlag = isShell
                ? flag.StartsWith('-') && flag.EndsWith('c')
                : cmdName.Equals("node", StringComparison.OrdinalIgnoreCase)
                    ? string.Equals(flag, "-e", StringComparison.Ordinal) || string.Equals(flag, "--eval", StringComparison.Ordinal)
                    : string.Equals(flag, "-c", StringComparison.Ordinal);

            if (!isEvalFlag)
            {
                continue;
            }

            string payload = tokens[j + 1].Value;
            if (isShell)
            {
                if (ContainsUnquotedChainingOrSubstitution(payload) || IsMutatingShellCommand(payload, depth + 1))
                {
                    return true;
                }
            }
            else if (CodeInterpreterMutationRegex().IsMatch(payload))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripLeadingCommandPath(string token)
    {
        int sep = Math.Max(token.LastIndexOf('/'), token.LastIndexOf('\\'));
        return sep >= 0 && sep + 1 < token.Length
            ? token[(sep + 1)..]
            : token;
    }

    private static List<ShellToken> TokenizeShellCommand(string command)
    {
        List<ShellToken> tokens = [];
        StringBuilder current = new();
        ShellQuoteState quoteState = default;
        bool hasToken = false;
        bool wasQuoted = false;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            QuoteTransition transition = quoteState.Advance(c);
            if (transition == QuoteTransition.Consumed)
            {
                hasToken = true;
                continue;
            }

            if (transition == QuoteTransition.QuoteToggled)
            {
                hasToken = true;
                wasQuoted = true;
                continue;
            }

            if (transition == QuoteTransition.LiteralFromEscape)
            {
                current.Append(c);
                hasToken = true;
                continue;
            }

            if (!quoteState.IsQuoted && char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    tokens.Add(new ShellToken(current.ToString(), wasQuoted));
                    current.Clear();
                    hasToken = false;
                    wasQuoted = false;
                }

                continue;
            }

            current.Append(c);
            hasToken = true;
        }

        if (hasToken)
        {
            tokens.Add(new ShellToken(current.ToString(), wasQuoted));
        }

        return tokens;
    }

    private static bool ContainsUnquotedChainingOrSubstitution(string command)
    {
        ShellQuoteState quoteState = default;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quoteState.Advance(c) != QuoteTransition.None || quoteState.InSingle)
            {
                continue;
            }

            // Command substitution is active both outside quotes and inside double quotes.
            if (c == '`' || (c == '$' && i + 1 < command.Length && command[i + 1] == '('))
            {
                return true;
            }

            if (!quoteState.InDouble && IsUnquotedChainingChar(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnquotedChainingChar(char c) =>
        c is ';' or '|' or '&' or '>' or '<' or '\n' or '\r';

    private static Regex[] CompileShellPatterns(IReadOnlyList<string> patterns)
    {
        List<Regex> regexes = new(patterns.Count);
        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            try
            {
                regexes.Add(new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture,
                    RegexTimeout));
            }
            catch (NotSupportedException)
            {
                // Patterns using backreferences or lookarounds are unsupported by the NonBacktracking engine.
                regexes.Add(new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
                    RegexTimeout));
            }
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

    private static ToolPermissionDecision Deny(string reason) => new(Allowed: false, Reason: reason);

    [GeneratedRegex(
        @"\b(?:open|write|writeFile|writeFileSync|appendFile|appendFileSync|unlink|unlinkSync|remove|rmSync|rmdir|rmdirSync|mkdir|mkdirSync|rename|renameSync|chmod|chown|system|popen|exec|execSync|execFile|spawn|spawnSync|subprocess|shutil)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 200)]
    private static partial Regex CodeInterpreterMutationRegex();

    [GeneratedRegex(
        @"(?:^|[\s'""=:/\\])(?:docker|podman|containerd)\.sock(?:$|[\s'""/:;&|<>),])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 200)]
    private static partial Regex ContainerRuntimeSocketRegex();

    private enum QuoteTransition
    {
        None = 0,
        Consumed = 1,
        QuoteToggled = 2,
        LiteralFromEscape = 3,
    }

    private struct ShellQuoteState
    {
        private bool _inSingle;
        private bool _inDouble;
        private bool _escaped;

        public readonly bool InSingle => _inSingle;

        public readonly bool InDouble => _inDouble;

        public readonly bool IsQuoted => _inSingle || _inDouble;

        public QuoteTransition Advance(char c)
        {
            if (_escaped)
            {
                _escaped = false;
                return QuoteTransition.LiteralFromEscape;
            }

            if (c == '\\' && !_inSingle)
            {
                _escaped = true;
                return QuoteTransition.Consumed;
            }

            if (c == '\'' && !_inDouble)
            {
                _inSingle = !_inSingle;
                return QuoteTransition.QuoteToggled;
            }

            if (c == '"' && !_inSingle)
            {
                _inDouble = !_inDouble;
                return QuoteTransition.QuoteToggled;
            }

            return QuoteTransition.None;
        }
    }

    private readonly record struct ShellToken(string Value, bool WasQuoted);
}
