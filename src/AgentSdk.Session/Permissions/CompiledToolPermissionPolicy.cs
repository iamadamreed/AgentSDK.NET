using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Compiled fail-closed permission policy enforcing canonical tool capabilities,
/// workspace boundary containment, protected-path globs, SSRF checks, read-only rules, and shell command constraints.
/// </summary>
public sealed class CompiledToolPermissionPolicy : IPermissionPolicy
{
    private const int MaxJsonRecursionDepth = 32;
    private const int StackAllocJsonByteLimit = 512;

    private enum FieldKind
    {
        FilePath = 0,
        WebUrl = 1,
        ShellCommand = 2,
    }

    private readonly uint _allowedMask;
    private readonly uint _deniedMask;
    private readonly bool _readOnlyWorkspace;
    private readonly WorkspacePathGuard _pathGuard;
    private readonly WebFetchUrlValidator _webFetchValidator;
    private readonly ShellCommandInspector _shellInspector;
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
        _readOnlyWorkspace = policy.ReadOnlyWorkspace;
        uint deniedMask = 0;
        foreach (ToolCapability capability in policy.Denied)
        {
            deniedMask |= ToCapabilityBit(capability);
        }

        if (_readOnlyWorkspace)
        {
            deniedMask |= ToCapabilityBit(ToolCapability.FileWrite);
        }

        uint allowedMask = 0;
        foreach (ToolCapability capability in policy.Allowed)
        {
            allowedMask |= ToCapabilityBit(capability);
        }

        // MCP-enabled personas may use deferred tool discovery (ToolSearch / search_tool) unless explicitly denied.
        if ((allowedMask & ToCapabilityBit(ToolCapability.McpAccess)) != 0
            && (deniedMask & ToCapabilityBit(ToolCapability.ToolDiscovery)) == 0)
        {
            allowedMask |= ToCapabilityBit(ToolCapability.ToolDiscovery);
        }

        _deniedMask = deniedMask;
        _allowedMask = allowedMask & ~deniedMask;

        _pathGuard = new WorkspacePathGuard(policy, workingDirectory, allowContainerRuntimeSockets);
        _webFetchValidator = new WebFetchUrlValidator(dnsResolver);
        _shellInspector = new ShellCommandInspector(
            _readOnlyWorkspace,
            allowContainerRuntimeSockets,
            policy.AllowedShellPrefixes,
            policy.DeniedShellPatterns);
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
        uint capBit = ToCapabilityBit(cap);
        if ((_deniedMask & capBit) != 0)
        {
            return ValueTask.FromResult(Deny($"Capability '{cap}' is denied by policy."));
        }

        if ((_allowedMask & capBit) == 0)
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

    /// <summary>
    /// Validates a <c>WebFetch</c> URL against scheme restrictions, loopback names, IP literal SSRF ranges,
    /// and DNS-resolved IP addresses via <see cref="AgentSdk.Abstractions.Security.SsrfAddressClassifier"/>.
    /// </summary>
    /// <param name="rawUrl">The candidate URL string to validate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The permission decision allowing or denying the URL.</returns>
    public ValueTask<ToolPermissionDecision> ValidateWebFetchUrlAsync(string rawUrl, CancellationToken ct = default) =>
        _webFetchValidator.ValidateUrlAsync(rawUrl, ct);

    private ToolPermissionDecision EvaluateFileAccess(string inputJson, ToolCapability capability)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return capability == ToolCapability.FileWrite
                ? Deny("Fail-closed: FileWrite requires a target path.")
                : new ToolPermissionDecision(Allowed: true);
        }

        List<string>? paths;
        try
        {
            paths = ExtractStringFields(inputJson, FieldKind.FilePath);
        }
        catch (JsonException ex)
        {
            return Deny($"Fail-closed: invalid JSON tool input ({ex.Message}).");
        }

        if (paths is null || paths.Count == 0)
        {
            return capability == ToolCapability.FileWrite
                ? Deny("Fail-closed: FileWrite requires a recognized target path.")
                : new ToolPermissionDecision(Allowed: true);
        }

        if (capability == ToolCapability.FileWrite && !HasNonEmptyPath(paths))
        {
            return Deny("Fail-closed: FileWrite requires a recognized target path.");
        }

        foreach (string rawPath in paths)
        {
            ToolPermissionDecision pathDecision = _pathGuard.ValidatePath(rawPath, capability);
            if (!pathDecision.Allowed)
            {
                return pathDecision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private async ValueTask<ToolPermissionDecision> EvaluateWebFetchAsync(string inputJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return Deny("Fail-closed: WebFetch requires a URL.");
        }

        List<string>? urls;
        try
        {
            urls = ExtractStringFields(inputJson, FieldKind.WebUrl);
        }
        catch (JsonException ex)
        {
            return Deny($"Fail-closed: invalid JSON WebFetch input ({ex.Message}).");
        }

        if (urls is null || urls.Count == 0)
        {
            return Deny("Fail-closed: WebFetch requires a recognized URL field.");
        }

        foreach (string rawUrl in urls)
        {
            ToolPermissionDecision decision = await _webFetchValidator.ValidateUrlAsync(rawUrl, ct).ConfigureAwait(false);
            if (!decision.Allowed)
            {
                return decision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private ToolPermissionDecision EvaluateShellCommand(string inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return _shellInspector.HasAllowlist
                ? Deny("Missing shell command for allowlisted policy.")
                : new ToolPermissionDecision(Allowed: true);
        }

        List<string>? commands;
        try
        {
            commands = ExtractStringFields(inputJson, FieldKind.ShellCommand);
        }
        catch (JsonException ex)
        {
            return Deny($"Fail-closed: invalid JSON shell input ({ex.Message}).");
        }

        if (commands is null || commands.Count == 0)
        {
            return _shellInspector.HasAllowlist
                ? Deny("Missing shell command field for allowlisted policy.")
                : new ToolPermissionDecision(Allowed: true);
        }

        foreach (string command in commands)
        {
            ToolPermissionDecision cmdDecision = _shellInspector.ValidateCommand(command);
            if (!cmdDecision.Allowed)
            {
                return cmdDecision;
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private static uint ToCapabilityBit(ToolCapability capability) =>
        (uint)capability < 32 ? (1u << (int)capability) : 0u;

    private static List<string>? ExtractStringFields(string inputJson, FieldKind kind)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(inputJson.Length);
        if (maxBytes <= StackAllocJsonByteLimit)
        {
            Span<byte> utf8Buf = stackalloc byte[StackAllocJsonByteLimit];
            int written = Encoding.UTF8.GetBytes(inputJson, utf8Buf);
            return ExtractStringFieldsUtf8(utf8Buf[..written], kind);
        }

        int exactBytes = Encoding.UTF8.GetByteCount(inputJson);
        if (exactBytes <= StackAllocJsonByteLimit)
        {
            Span<byte> utf8Buf = stackalloc byte[StackAllocJsonByteLimit];
            int written = Encoding.UTF8.GetBytes(inputJson, utf8Buf);
            return ExtractStringFieldsUtf8(utf8Buf[..written], kind);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(exactBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(inputJson, rented);
            return ExtractStringFieldsUtf8(rented.AsSpan(0, written), kind);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static List<string>? ExtractStringFieldsUtf8(ReadOnlySpan<byte> utf8Json, FieldKind kind)
    {
        Utf8JsonReader reader = new(utf8Json);
        List<string>? values = null;
        int containerDepth = 0;
        ulong arrayCollectMask = 0;
        bool pendingMatch = false;

        while (reader.Read())
        {
            ProcessJsonToken(ref reader, kind, ref containerDepth, ref arrayCollectMask, ref pendingMatch, ref values);
        }

        return values;
    }

    private static void ProcessJsonToken(
        ref Utf8JsonReader reader,
        FieldKind kind,
        ref int containerDepth,
        ref ulong arrayCollectMask,
        ref bool pendingMatch,
        ref List<string>? values)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                pendingMatch = false;
                if (containerDepth >= MaxJsonRecursionDepth) { reader.Skip(); return; }
                containerDepth++;
                arrayCollectMask &= ~(1UL << containerDepth);
                return;
            case JsonTokenType.StartArray:
                bool collectArray = pendingMatch || (containerDepth > 0 && (arrayCollectMask & (1UL << containerDepth)) != 0);
                pendingMatch = false;
                if (containerDepth >= MaxJsonRecursionDepth) { reader.Skip(); return; }
                containerDepth++;
                arrayCollectMask = collectArray
                    ? arrayCollectMask | (1UL << containerDepth)
                    : arrayCollectMask & ~(1UL << containerDepth);
                return;
            case JsonTokenType.EndObject:
            case JsonTokenType.EndArray:
                if (containerDepth > 0)
                {
                    arrayCollectMask &= ~(1UL << containerDepth);
                    containerDepth--;
                }

                pendingMatch = false;
                return;
            case JsonTokenType.PropertyName:
                pendingMatch = IsMatchingField(ref reader, kind);
                return;
            case JsonTokenType.String:
                if (containerDepth <= MaxJsonRecursionDepth
                    && (pendingMatch || (containerDepth > 0 && (arrayCollectMask & (1UL << containerDepth)) != 0))
                    && reader.GetString() is { } str)
                {
                    (values ??= []).Add(str);
                }

                pendingMatch = false;
                return;
            default:
                pendingMatch = false;
                return;
        }
    }

    private static bool IsMatchingField(ref Utf8JsonReader reader, FieldKind kind) =>
        kind switch
        {
            FieldKind.FilePath =>
                reader.ValueTextEquals("path"u8)
                || reader.ValueTextEquals("file_path"u8)
                || reader.ValueTextEquals("filePath"u8)
                || reader.ValueTextEquals("target_file"u8)
                || reader.ValueTextEquals("Path"u8)
                || reader.ValueTextEquals("notebook_path"u8)
                || reader.ValueTextEquals("cwd"u8)
                || reader.ValueTextEquals("directory"u8)
                || reader.ValueTextEquals("old_path"u8)
                || reader.ValueTextEquals("new_path"u8)
                || reader.ValueTextEquals("source"u8)
                || reader.ValueTextEquals("destination"u8),
            FieldKind.WebUrl =>
                reader.ValueTextEquals("url"u8)
                || reader.ValueTextEquals("uri"u8)
                || reader.ValueTextEquals("href"u8)
                || reader.ValueTextEquals("endpoint"u8)
                || reader.ValueTextEquals("target_url"u8)
                || reader.ValueTextEquals("Url"u8),
            FieldKind.ShellCommand =>
                reader.ValueTextEquals("command"u8)
                || reader.ValueTextEquals("cmd"u8)
                || reader.ValueTextEquals("CommandLine"u8),
            _ => false,
        };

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

    private static ToolPermissionDecision Deny(string reason) => new(Allowed: false, Reason: reason);
}
