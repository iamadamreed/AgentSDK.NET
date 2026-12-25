using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Compiled fail-closed permission policy enforcing canonical tool capabilities,
/// workspace boundary containment, protected-path globs, SSRF checks, read-only rules, and shell command constraints.
/// </summary>
public sealed class CompiledToolPermissionPolicy : IPermissionPolicy
{
    private const int MaxJsonRecursionDepth = 32;
    private const int MaxShellInspectionDepth = 8;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly string[] DefaultProtectedPaths =
    [
        ".git/**",
        ".claude/**",
        ".gemini/**",
        ".vscode/**",
    ];

    private static readonly string[] FilePathFieldNames =
    [
        "path",
        "file_path",
        "filePath",
        "target_file",
        "Path",
        "notebook_path",
        "cwd",
        "directory",
        "old_path",
        "new_path",
        "source",
        "destination",
    ];

    private static readonly string[] WebUrlFieldNames =
    [
        "url",
        "uri",
        "href",
        "endpoint",
        "target_url",
        "Url",
    ];

    private static readonly string[] ShellCommandFieldNames =
    [
        "command",
        "cmd",
        "CommandLine",
    ];

    private static readonly HashSet<string> MutatingSingleCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "rm", "mv", "cp", "chmod", "chown", "touch", "mkdir", "rmdir", "truncate",
        "tee", "dd", "ln", "unlink", "wget", "install", "apt", "apt-get", "yum",
        "dnf", "brew",
    };

    private static readonly HashSet<string> MutatingGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "commit", "push", "reset", "checkout", "clean", "merge", "rebase", "apply",
        "rm", "mv", "add", "stash", "cherry-pick", "revert",
    };

    private static readonly HashSet<string> ShellInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh",
    };

    private static readonly HashSet<string> CodeInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "python", "python3", "node",
    };

    private static readonly Regex CodeInterpreterMutationRegex = new(
        @"\b(?:open|write|writeFile|writeFileSync|appendFile|appendFileSync|unlink|unlinkSync|remove|rmSync|rmdir|rmdirSync|mkdir|mkdirSync|rename|renameSync|chmod|chown|system|popen|exec|execSync|execFile|spawn|spawnSync|subprocess|shutil)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture,
        RegexTimeout);

    private static readonly Regex ContainerRuntimeSocketRegex = new(
        @"(?:^|[\s'""=:/\\])(?:docker|podman|containerd)\.sock(?:$|[\s'""/:;&|<>),])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture,
        RegexTimeout);

    private readonly HashSet<ToolCapability> _allowed;
    private readonly HashSet<ToolCapability> _denied;
    private readonly bool _readOnlyWorkspace;
    private readonly bool _allowContainerRuntimeSockets;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _dnsResolver;
    private readonly string _normalizedWorkingDir;
    private readonly string _workingDirWithSeparator;
    private readonly StringComparison _pathComparison;
    private readonly string[] _protectedPathGlobs;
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
        IToolPolicyCompiler? compiler,
        AgentProviderId? provider)
        : this(policy, workingDirectory, compiler, provider, dnsResolver: null, allowContainerRuntimeSockets: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="CompiledToolPermissionPolicy"/> with optional DNS resolution
    /// and container runtime socket controls.
    /// </summary>
    /// <param name="policy">The canonical tool policy specification.</param>
    /// <param name="workingDirectory">The workspace root directory used for containment checks.</param>
    /// <param name="compiler">Optional tool policy compiler for mapping raw tool names.</param>
    /// <param name="provider">Optional provider identifier for provider-specific raw tool mapping.</param>
    /// <param name="dnsResolver">Optional injectable DNS resolver used during <c>WebFetch</c> SSRF validation.</param>
    /// <param name="allowContainerRuntimeSockets">
    /// Whether file and shell calls referencing container runtime sockets (<c>docker.sock</c>, <c>podman.sock</c>,
    /// <c>containerd.sock</c>) are permitted.
    /// </param>
    public CompiledToolPermissionPolicy(
        ToolPolicySpec policy,
        string workingDirectory,
        IToolPolicyCompiler? compiler = null,
        AgentProviderId? provider = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        bool allowContainerRuntimeSockets = false)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        _compiler = compiler ?? new ToolPolicyCompiler();
        _provider = provider;
        _dnsResolver = dnsResolver;
        _allowContainerRuntimeSockets = allowContainerRuntimeSockets;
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

        _normalizedWorkingDir = Path.TrimEndingDirectorySeparator(ResolveCanonicalPathSafe(workingDirectory));
        _workingDirWithSeparator = string.Concat(_normalizedWorkingDir, Path.DirectorySeparatorChar);
        _pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        _protectedPathGlobs = NormalizeProtectedGlobs(policy);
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
            return ValueTask.FromResult(Deny($"Fail-closed: unknown tool capability for '{request.RawToolName}'."));
        }

        ToolCapability cap = capability.Value;
        if (_denied.Contains(cap))
        {
            return ValueTask.FromResult(Deny($"Capability '{cap}' is denied by policy."));
        }

        if (!_allowed.Contains(cap))
        {
            return ValueTask.FromResult(Deny($"Capability '{cap}' is not in the allowed policy list."));
        }

        if (_readOnlyWorkspace && cap == ToolCapability.FileWrite)
        {
            return ValueTask.FromResult(Deny("Workspace is read-only; FileWrite is denied."));
        }

        if (cap is ToolCapability.FileRead or ToolCapability.FileSearch or ToolCapability.FileWrite)
        {
            return ValueTask.FromResult(EvaluateFileAccess(request.InputJson, cap));
        }

        if (cap == ToolCapability.WebFetch)
        {
            return EvaluateWebFetchAsync(request.InputJson, ct);
        }

        if (cap == ToolCapability.ShellExec)
        {
            return ValueTask.FromResult(EvaluateShellCommand(request.InputJson));
        }

        return ValueTask.FromResult(new ToolPermissionDecision(Allowed: true));
    }

    private ToolPermissionDecision EvaluateFileAccess(string inputJson, ToolCapability capability)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return capability == ToolCapability.FileWrite
                ? Deny("Fail-closed: FileWrite requires a target path.")
                : new ToolPermissionDecision(Allowed: true);
        }

        List<string> paths;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(inputJson);
            paths = ExtractStringFieldsRecursive(doc.RootElement, FilePathFieldNames, depth: 0);
        }
        catch (JsonException ex)
        {
            return Deny($"Fail-closed: invalid JSON tool input ({ex.Message}).");
        }

        if (capability == ToolCapability.FileWrite && !HasNonEmptyPath(paths))
        {
            return Deny("Fail-closed: FileWrite requires a recognized target path.");
        }

        foreach (string rawPath in paths)
        {
            ToolPermissionDecision pathDecision = ValidatePath(rawPath, capability);
            if (!pathDecision.Allowed)
            {
                return pathDecision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private ToolPermissionDecision ValidatePath(string rawPath, ToolCapability capability)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return capability == ToolCapability.FileWrite
                ? Deny("Fail-closed: FileWrite target path cannot be empty.")
                : new ToolPermissionDecision(Allowed: true);
        }

        string candidate;
        try
        {
            string combined = Path.IsPathRooted(rawPath)
                ? rawPath
                : Path.Combine(_normalizedWorkingDir, rawPath);
            candidate = ResolveCanonicalPath(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return Deny($"Invalid path '{rawPath}': {ex.Message}");
        }

        if (!_allowContainerRuntimeSockets
            && (TouchesContainerRuntimeSocket(rawPath) || TouchesContainerRuntimeSocket(candidate)))
        {
            return Deny($"Access to container runtime socket path '{rawPath}' is denied.");
        }

        bool isInsideWorkspace = string.Equals(candidate, _normalizedWorkingDir, _pathComparison)
            || candidate.StartsWith(_workingDirWithSeparator, _pathComparison);

        if (!isInsideWorkspace)
        {
            return Deny($"Path '{rawPath}' escapes working directory boundary.");
        }

        return CheckProtectedPaths(candidate);
    }

    private ToolPermissionDecision CheckProtectedPaths(string candidate)
    {
        if (_protectedPathGlobs.Length == 0
            || string.Equals(candidate, _normalizedWorkingDir, _pathComparison))
        {
            return new ToolPermissionDecision(Allowed: true);
        }

        string relative = Path.GetRelativePath(_normalizedWorkingDir, candidate).Replace('\\', '/');
        if (relative.Length == 0)
        {
            return new ToolPermissionDecision(Allowed: true);
        }

        if (PathGlobMatcher.IsMatchAny(relative, _protectedPathGlobs, out _, _pathComparison))
        {
            return Deny($"Path '{relative}' matches a protected path pattern.");
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    /// <summary>
    /// Validates a <c>WebFetch</c> URL against scheme restrictions, loopback names, IP literal SSRF ranges,
    /// and DNS-resolved IP addresses via <see cref="SsrfAddressClassifier"/>.
    /// </summary>
    /// <param name="rawUrl">The candidate URL string to validate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The permission decision allowing or denying the URL.</returns>
    public async ValueTask<ToolPermissionDecision> ValidateWebFetchUrlAsync(string rawUrl, CancellationToken ct = default)
    {
        ToolPermissionDecision syncDecision = ValidateWebFetchUrl(rawUrl, out string host, out bool isIpLiteral);
        if (!syncDecision.Allowed || isIpLiteral)
        {
            return syncDecision;
        }

        return await ValidateResolvedHostAsync(host, ct).ConfigureAwait(false);
    }

    private async ValueTask<ToolPermissionDecision> EvaluateWebFetchAsync(string inputJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return Deny("Fail-closed: WebFetch requires a URL.");
        }

        List<string> urls;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(inputJson);
            urls = ExtractStringFieldsRecursive(doc.RootElement, WebUrlFieldNames, depth: 0);
        }
        catch (JsonException ex)
        {
            return Deny($"Fail-closed: invalid JSON WebFetch input ({ex.Message}).");
        }

        if (urls.Count == 0)
        {
            return Deny("Fail-closed: WebFetch requires a recognized URL field.");
        }

        foreach (string rawUrl in urls)
        {
            ToolPermissionDecision decision = await ValidateWebFetchUrlAsync(rawUrl, ct).ConfigureAwait(false);
            if (!decision.Allowed)
            {
                return decision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private static ToolPermissionDecision ValidateWebFetchUrl(string rawUrl, out string host, out bool isIpLiteral)
    {
        host = string.Empty;
        isIpLiteral = false;

        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return Deny($"Fail-closed: invalid WebFetch URL '{rawUrl}'.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Deny($"WebFetch scheme '{uri.Scheme}' is not allowed; only http and https are permitted.");
        }

        host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (host.Length == 0)
        {
            return Deny("Fail-closed: WebFetch URL has an empty host.");
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return Deny($"WebFetch to loopback host '{host}' is denied.");
        }

        string candidateHost = host.Length >= 2 && host[0] == '[' && host[^1] == ']'
            ? host[1..^1]
            : host;

        if (IPAddress.TryParse(candidateHost, out IPAddress? ipAddress))
        {
            isIpLiteral = true;
            return SsrfAddressClassifier.IsBlockedAddress(ipAddress, allowLoopback: false, includeLocalInterfaces: true)
                ? Deny($"WebFetch to private, loopback, link-local, or mapped IP '{host}' is denied.")
                : new ToolPermissionDecision(Allowed: true);
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private async ValueTask<ToolPermissionDecision> ValidateResolvedHostAsync(string host, CancellationToken ct)
    {
        bool hasCustomResolver = _dnsResolver is not null;
        IPAddress[] addresses;
        try
        {
            addresses = hasCustomResolver
                ? await _dnsResolver!(host, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SocketException ex)
        {
            // Explicitly injected resolvers fail closed; default system DNS tolerates offline/non-resolving domains
            // because transport proxies/gateways enforce fail-closed connect-time validation.
            return hasCustomResolver
                ? Deny($"Fail-closed: DNS resolution failed for WebFetch host '{host}' ({ex.Message}).")
                : new ToolPermissionDecision(Allowed: true);
        }
        catch (ArgumentException ex)
        {
            return Deny($"Fail-closed: invalid WebFetch host '{host}' ({ex.Message}).");
        }

        if (addresses.Length == 0)
        {
            return hasCustomResolver
                ? Deny($"Fail-closed: DNS resolution returned no addresses for WebFetch host '{host}'.")
                : new ToolPermissionDecision(Allowed: true);
        }

        foreach (IPAddress address in addresses)
        {
            if (SsrfAddressClassifier.IsBlockedAddress(address, allowLoopback: false, includeLocalInterfaces: true))
            {
                return Deny($"WebFetch host '{host}' resolved to a blocked non-public, loopback, link-local, or local IP address.");
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private static bool TouchesContainerRuntimeSocket(string path)
    {
        ReadOnlySpan<char> remaining = path.AsSpan();
        while (!remaining.IsEmpty)
        {
            int sep = remaining.IndexOfAny('/', '\\');
            ReadOnlySpan<char> segment = sep >= 0 ? remaining[..sep] : remaining;
            if (IsContainerRuntimeSocketName(segment))
            {
                return true;
            }

            if (sep < 0)
            {
                break;
            }

            remaining = remaining[(sep + 1)..];
        }

        return false;
    }

    private static bool IsContainerRuntimeSocketName(ReadOnlySpan<char> segment) =>
        segment.Equals("docker.sock", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("podman.sock", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("containerd.sock", StringComparison.OrdinalIgnoreCase);

    private ToolPermissionDecision EvaluateShellCommand(string inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return _allowedShellPrefixes.Length > 0
                ? Deny("Missing shell command for allowlisted policy.")
                : new ToolPermissionDecision(Allowed: true);
        }

        List<string> commands;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(inputJson);
            commands = ExtractStringFieldsRecursive(doc.RootElement, ShellCommandFieldNames, depth: 0);
        }
        catch (JsonException ex)
        {
            return Deny($"Fail-closed: invalid JSON shell input ({ex.Message}).");
        }

        if (commands.Count == 0)
        {
            return _allowedShellPrefixes.Length > 0
                ? Deny("Missing shell command field for allowlisted policy.")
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
            return ContainerRuntimeSocketRegex.IsMatch(trimmedCommand)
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
            if (tokens.Count == 0)
            {
                return false;
            }

            if (HasMutatingInvocation(tokens, depth))
            {
                return true;
            }

            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool HasMutatingInvocation(List<ShellToken> tokens, int depth)
    {
        int i = 0;
        while (i < tokens.Count)
        {
            ShellToken token = tokens[i];
            if (token.WasQuoted)
            {
                i++;
                continue;
            }

            string cmdName = StripLeadingCommandPath(token.Value);
            if (MutatingSingleCommands.Contains(cmdName))
            {
                return true;
            }

            if (IsMutatingCompositeCommand(tokens, i, cmdName))
            {
                return true;
            }

            if (IsMutatingInterpreterPayload(tokens, i, cmdName, depth))
            {
                return true;
            }

            i++;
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
                : (cmdName.Equals("node", StringComparison.OrdinalIgnoreCase)
                    ? string.Equals(flag, "-e", StringComparison.Ordinal) || string.Equals(flag, "--eval", StringComparison.Ordinal)
                    : string.Equals(flag, "-c", StringComparison.Ordinal));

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
            else if (CodeInterpreterMutationRegex.IsMatch(payload))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripLeadingCommandPath(string token)
    {
        int lastSlash = token.LastIndexOf('/');
        int lastBackslash = token.LastIndexOf('\\');
        int sep = Math.Max(lastSlash, lastBackslash);
        return sep >= 0 && sep + 1 < token.Length
            ? token[(sep + 1)..]
            : token;
    }

    private static List<ShellToken> TokenizeShellCommand(string command)
    {
        List<ShellToken> tokens = [];
        StringBuilder current = new();
        ShellTokenizerState state = default;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (state.ProcessChar(c, current, tokens))
            {
                continue;
            }

            current.Append(c);
            state.HasToken = true;
        }

        if (state.HasToken)
        {
            tokens.Add(new ShellToken(current.ToString(), state.WasQuoted));
        }

        return tokens;
    }

    private struct ShellTokenizerState
    {
        public bool InSingle;
        public bool InDouble;
        public bool Escaped;
        public bool HasToken;
        public bool WasQuoted;

        public bool ProcessChar(char c, StringBuilder current, List<ShellToken> tokens)
        {
            if (Escaped)
            {
                Escaped = false;
                current.Append(c);
                HasToken = true;
                return true;
            }

            if (c == '\\' && !InSingle)
            {
                Escaped = true;
                HasToken = true;
                return true;
            }

            if (c == '\'' && !InDouble)
            {
                InSingle = !InSingle;
                HasToken = true;
                WasQuoted = true;
                return true;
            }

            if (c == '"' && !InSingle)
            {
                InDouble = !InDouble;
                HasToken = true;
                WasQuoted = true;
                return true;
            }

            if (!InSingle && !InDouble && char.IsWhiteSpace(c))
            {
                if (HasToken)
                {
                    tokens.Add(new ShellToken(current.ToString(), WasQuoted));
                    current.Clear();
                    HasToken = false;
                    WasQuoted = false;
                }

                return true;
            }

            return false;
        }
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

            if (!inDouble && IsUnquotedChainingChar(c))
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

    private static bool IsUnquotedChainingChar(char c) =>
        c is ';' or '|' or '&' or '>' or '<' or '\n' or '\r';

    private static List<string> ExtractStringFieldsRecursive(JsonElement element, string[] fieldNames, int depth)
    {
        List<string> values = [];
        ExtractStringFieldsCore(element, fieldNames, depth, values);
        return values;
    }

    private static void ExtractStringFieldsCore(JsonElement element, string[] fieldNames, int depth, List<string> values)
    {
        if (depth > MaxJsonRecursionDepth)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                ExtractStringFieldsCore(item, fieldNames, depth + 1, values);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (IsMatchingField(property.Name, fieldNames))
            {
                CollectMatchingStrings(property.Value, fieldNames, depth + 1, values);
            }
            else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                ExtractStringFieldsCore(property.Value, fieldNames, depth + 1, values);
            }
        }
    }

    private static void CollectMatchingStrings(JsonElement value, string[] fieldNames, int depth, List<string> values)
    {
        if (depth > MaxJsonRecursionDepth)
        {
            return;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            string? str = value.GetString();
            if (str is not null)
            {
                values.Add(str);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                CollectMatchingStrings(item, fieldNames, depth + 1, values);
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            ExtractStringFieldsCore(value, fieldNames, depth + 1, values);
        }
    }

    private static bool IsMatchingField(string propertyName, string[] fieldNames)
    {
        foreach (string fieldName in fieldNames)
        {
            if (string.Equals(propertyName, fieldName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonEmptyPath(List<string> paths)
    {
        foreach (string path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveCanonicalPathSafe(string path)
    {
        try
        {
            return ResolveCanonicalPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string ResolveCanonicalPath(string path)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(fullPath))
        {
            return Path.GetFullPath(path);
        }

        Stack<string> trailingSegments = new();
        string current = fullPath;

        while (true)
        {
            FileSystemInfo? info = TryGetExistingOrLinkInfo(current);
            if (info is not null)
            {
                string resolvedBase = ResolveLinkBase(info, current);
                while (trailingSegments.Count > 0)
                {
                    resolvedBase = Path.Combine(resolvedBase, trailingSegments.Pop());
                }

                return Path.GetFullPath(resolvedBase);
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                return fullPath;
            }

            trailingSegments.Push(Path.GetFileName(current));
            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    private static FileSystemInfo? TryGetExistingOrLinkInfo(string path)
    {
        FileInfo fileInfo = new(path);
        if (fileInfo.LinkTarget is not null || fileInfo.Exists)
        {
            return fileInfo;
        }

        DirectoryInfo dirInfo = new(path);
        if (dirInfo.LinkTarget is not null || dirInfo.Exists)
        {
            return dirInfo;
        }

        return null;
    }

    private static string ResolveLinkBase(FileSystemInfo info, string currentPath)
    {
        if (info.LinkTarget is null)
        {
            return Path.GetFullPath(currentPath);
        }

        FileSystemInfo? finalTarget = info.ResolveLinkTarget(returnFinalTarget: true);
        if (finalTarget is not null)
        {
            return Path.GetFullPath(finalTarget.FullName);
        }

        string linkTarget = info.LinkTarget;
        if (Path.IsPathRooted(linkTarget))
        {
            return Path.GetFullPath(linkTarget);
        }

        string? parent = Path.GetDirectoryName(currentPath);
        return Path.GetFullPath(parent is null ? linkTarget : Path.Combine(parent, linkTarget));
    }

    private static string[] NormalizeProtectedGlobs(ToolPolicySpec policy)
    {
        IEnumerable<string> source = policy.IncludeDefaultProtectedPaths
            ? DefaultProtectedPaths.Concat(policy.ProtectedPaths)
            : policy.ProtectedPaths;

        List<string> normalized = [];
        foreach (string rawGlob in source)
        {
            if (string.IsNullOrWhiteSpace(rawGlob))
            {
                continue;
            }

            string glob = PathGlobMatcher.NormalizePath(rawGlob);
            if (glob.Length > 0)
            {
                normalized.Add(glob);
            }
        }

        return [.. normalized];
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

    private static ToolPermissionDecision Deny(string reason) => new(Allowed: false, Reason: reason);

    private readonly record struct ShellToken(string Value, bool WasQuoted);
}
