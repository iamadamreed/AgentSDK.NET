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

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> MutatingSingleCommandsLookup =
        MutatingSingleCommands.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> MutatingGitSubcommandsLookup =
        MutatingGitSubcommands.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> ShellInterpretersLookup =
        ShellInterpreters.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CodeInterpretersLookup =
        CodeInterpreters.GetAlternateLookup<ReadOnlySpan<char>>();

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
        ReadOnlySpan<char> trimmed = command.AsSpan().Trim();
        if (trimmed.IsEmpty)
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
        if (socketDecision is { } deniedSocket)
        {
            return deniedSocket;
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

    private ToolPermissionDecision? CheckDeniedContainerSocketInShell(ReadOnlySpan<char> trimmedCommand)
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

    private bool MatchesAllowedPrefix(ReadOnlySpan<char> trimmedCommand)
    {
        foreach (string prefix in _allowedShellPrefixes)
        {
            if (!trimmedCommand.StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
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

    private static bool IsMutatingShellCommand(ReadOnlySpan<char> trimmedCommand, int depth)
    {
        if (depth > MaxShellInspectionDepth)
        {
            return true;
        }

        try
        {
            List<ShellToken> tokens = TokenizeShellCommand(trimmedCommand);
            return tokens.Count > 0 && HasMutatingInvocation(trimmedCommand, tokens, depth);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool HasMutatingInvocation(ReadOnlySpan<char> command, List<ShellToken> tokens, int depth)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            ShellToken token = tokens[i];
            if (token.WasQuoted)
            {
                continue;
            }

            ReadOnlySpan<char> cmdName = StripLeadingCommandPath(token.AsSpan(command));
            if (MutatingSingleCommandsLookup.Contains(cmdName)
                || IsMutatingCompositeCommand(command, tokens, i, cmdName)
                || IsMutatingInterpreterPayload(command, tokens, i, cmdName, depth))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingCompositeCommand(
        ReadOnlySpan<char> command,
        List<ShellToken> tokens,
        int index,
        ReadOnlySpan<char> cmdName)
    {
        if (index + 1 >= tokens.Count)
        {
            return false;
        }

        ReadOnlySpan<char> next = tokens[index + 1].AsSpan(command);
        return (cmdName.Equals("pip", StringComparison.OrdinalIgnoreCase) && next.Equals("install", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("npm", StringComparison.OrdinalIgnoreCase) && (next.Equals("install", StringComparison.OrdinalIgnoreCase) || next.Equals("ci", StringComparison.OrdinalIgnoreCase)))
            || (cmdName.Equals("pnpm", StringComparison.OrdinalIgnoreCase) && next.Equals("install", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("yarn", StringComparison.OrdinalIgnoreCase) && next.Equals("add", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) && next.Equals("add", StringComparison.OrdinalIgnoreCase))
            || (cmdName.Equals("sed", StringComparison.OrdinalIgnoreCase) && next.StartsWith("-i", StringComparison.Ordinal))
            || (cmdName.Equals("perl", StringComparison.OrdinalIgnoreCase) && next.StartsWith("-i", StringComparison.Ordinal))
            || (cmdName.Equals("git", StringComparison.OrdinalIgnoreCase) && MutatingGitSubcommandsLookup.Contains(next));
    }

    private static bool IsMutatingInterpreterPayload(
        ReadOnlySpan<char> command,
        List<ShellToken> tokens,
        int index,
        ReadOnlySpan<char> cmdName,
        int depth)
    {
        bool isShell = ShellInterpretersLookup.Contains(cmdName);
        bool isCode = CodeInterpretersLookup.Contains(cmdName);
        if (!isShell && !isCode)
        {
            return false;
        }

        for (int j = index + 1; j < tokens.Count - 1; j++)
        {
            ReadOnlySpan<char> flag = tokens[j].AsSpan(command);
            bool isEvalFlag = isShell
                ? flag.StartsWith('-') && flag.EndsWith('c')
                : cmdName.Equals("node", StringComparison.OrdinalIgnoreCase)
                    ? flag.Equals("-e", StringComparison.Ordinal) || flag.Equals("--eval", StringComparison.Ordinal)
                    : flag.Equals("-c", StringComparison.Ordinal);

            if (!isEvalFlag)
            {
                continue;
            }

            ReadOnlySpan<char> payload = tokens[j + 1].AsSpan(command);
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

    private static ReadOnlySpan<char> StripLeadingCommandPath(ReadOnlySpan<char> token)
    {
        int sep = token.LastIndexOfAny('/', '\\');
        return sep >= 0 && sep + 1 < token.Length
            ? token[(sep + 1)..]
            : token;
    }

    private static List<ShellToken> TokenizeShellCommand(ReadOnlySpan<char> command)
    {
        List<ShellToken> tokens = [];
        StringBuilder? current = null;
        ShellQuoteState quoteState = default;
        bool hasToken = false;
        bool wasQuoted = false;
        bool needsBuilder = false;
        int sliceStart = -1;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            QuoteTransition transition = quoteState.Advance(c);
            if (transition is QuoteTransition.Consumed or QuoteTransition.QuoteToggled)
            {
                EnsureBuilder(command, i, sliceStart, hasToken, ref needsBuilder, ref current);
                hasToken = true;
                wasQuoted |= transition == QuoteTransition.QuoteToggled;
            }
            else if (transition == QuoteTransition.LiteralFromEscape)
            {
                current!.Append(c);
                hasToken = true;
            }
            else if (!quoteState.IsQuoted && char.IsWhiteSpace(c))
            {
                FlushToken(tokens, command, i, current, ref hasToken, ref wasQuoted, ref needsBuilder, ref sliceStart);
            }
            else
            {
                if (!hasToken) { sliceStart = i; hasToken = true; }
                if (needsBuilder) { current!.Append(c); }
            }
        }

        FlushToken(tokens, command, command.Length, current, ref hasToken, ref wasQuoted, ref needsBuilder, ref sliceStart);
        return tokens;
    }

    private static void EnsureBuilder(
        ReadOnlySpan<char> command,
        int index,
        int sliceStart,
        bool hasToken,
        ref bool needsBuilder,
        ref StringBuilder? current)
    {
        if (needsBuilder)
        {
            return;
        }

        current ??= new StringBuilder();
        current.Clear();
        if (hasToken && sliceStart >= 0)
        {
            current.Append(command[sliceStart..index]);
        }

        needsBuilder = true;
    }

    private static void FlushToken(
        List<ShellToken> tokens,
        ReadOnlySpan<char> command,
        int endIndex,
        StringBuilder? current,
        ref bool hasToken,
        ref bool wasQuoted,
        ref bool needsBuilder,
        ref int sliceStart)
    {
        if (!hasToken)
        {
            return;
        }

        tokens.Add(needsBuilder
            ? new ShellToken(current!.ToString(), 0, 0, wasQuoted)
            : new ShellToken(null, sliceStart, endIndex - sliceStart, wasQuoted));
        hasToken = false;
        wasQuoted = false;
        needsBuilder = false;
        sliceStart = -1;
    }

    private static bool ContainsUnquotedChainingOrSubstitution(ReadOnlySpan<char> command)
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

    private readonly record struct ShellToken(string? Materialized, int Start, int Length, bool WasQuoted)
    {
        public ReadOnlySpan<char> AsSpan(ReadOnlySpan<char> command) =>
            Materialized is not null ? Materialized.AsSpan() : command.Slice(Start, Length);
    }
}
