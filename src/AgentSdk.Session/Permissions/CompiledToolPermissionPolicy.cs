using System.Net;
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

    private readonly HashSet<ToolCapability> _allowed;
    private readonly HashSet<ToolCapability> _denied;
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

    private static ToolPermissionDecision Deny(string reason) => new(Allowed: false, Reason: reason);
}
