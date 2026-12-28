using System.Collections.Frozen;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Acp;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Antigravity;

/// <summary>
/// Antigravity-specific ACP v1 connection that configures <c>systemPrompt.append</c>,
/// classifies built-in Antigravity tool names, and resolves <c>_meta.antigravity.turnUsage</c> metrics.
/// </summary>
/// <remarks>
/// Appends <see cref="HarnessStartSpec.SystemPromptSnapshot"/> via <c>_meta.antigravity.systemPrompt.append</c>
/// strictly on <see cref="StartMode.New"/> (verified on <c>agy 1.6.3</c> that <c>session/resume</c> and
/// <c>session/fork</c> additively append on top of existing history), maps <c>call_mcp_tool</c> to
/// <see cref="CanonicalToolKind.McpTool"/>, and resolves <c>_meta.antigravity.turnUsage</c> via
/// <see cref="ResolveUsageElement"/> without double-counting <c>thoughtTokens</c> into <c>OutputTokens</c>.
/// </remarks>
public sealed class AntigravityHarnessConnection : AcpHarnessConnectionBase
{
    private static readonly FrozenDictionary<string, CanonicalToolKind> s_toolKindMap =
        new Dictionary<string, CanonicalToolKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["read_file"] = CanonicalToolKind.FileRead,
            ["view_file"] = CanonicalToolKind.FileRead,
            ["grep_search"] = CanonicalToolKind.FileSearch,
            ["find_by_name"] = CanonicalToolKind.FileSearch,
            ["list_dir"] = CanonicalToolKind.FileSearch,
            ["edit_file"] = CanonicalToolKind.FileWrite,
            ["write_file"] = CanonicalToolKind.FileWrite,
            ["write_to_file"] = CanonicalToolKind.FileWrite,
            ["replace_file_content"] = CanonicalToolKind.FileWrite,
            ["run_command"] = CanonicalToolKind.ShellExec,
            ["fetch_url"] = CanonicalToolKind.WebFetch,
            ["read_url_content"] = CanonicalToolKind.WebFetch,
            ["web_fetch"] = CanonicalToolKind.WebFetch,
            ["search_web"] = CanonicalToolKind.WebSearch,
            ["call_mcp_tool"] = CanonicalToolKind.McpTool,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="AntigravityHarnessConnection"/> class.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="rpc">The JSON-RPC 2.0 connection bound to process stdin.</param>
    /// <param name="permissionCallback">The runtime permission evaluator.</param>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    public AntigravityHarnessConnection(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback,
        TimeProvider? timeProvider = null)
        : base(spec, rpc, permissionCallback, AntigravityHarnessDriver.Capabilities, timeProvider)
    {
    }

    /// <summary>
    /// Maps a canonical <see cref="ReasoningEffort"/> level to Antigravity's ACP <c>thought_level</c> value.
    /// </summary>
    /// <param name="effort">The canonical reasoning effort level.</param>
    /// <returns>The wire value (<c>low</c>, <c>medium</c>, <c>high</c>, or <c>xhigh</c>).</returns>
    public static string MapReasoningEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unsupported reasoning effort level."),
    };

    /// <inheritdoc />
    protected override IReadOnlyList<KeyValuePair<string, string>> GetInitialSessionConfigOptions(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        List<KeyValuePair<string, string>> options = [];
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            options.Add(new KeyValuePair<string, string>("model", spec.Model));
        }

        if (spec.Effort is { } effort)
        {
            options.Add(new KeyValuePair<string, string>("thought_level", MapReasoningEffort(effort)));
        }

        return options;
    }

    /// <inheritdoc />
    protected override void WriteSessionOpenMeta(Utf8JsonWriter writer, HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(spec);

        bool includeSystemPrompt = spec.Mode == StartMode.New && !string.IsNullOrWhiteSpace(spec.SystemPromptSnapshot);
        string[] eagerServers = GetEagerMcpServerNames(spec.McpServers);
        if (!includeSystemPrompt && eagerServers.Length == 0)
        {
            return;
        }

        writer.WritePropertyName("_meta"u8);
        writer.WriteStartObject();
        writer.WritePropertyName("antigravity"u8);
        writer.WriteStartObject();
        if (includeSystemPrompt)
        {
            writer.WritePropertyName("systemPrompt"u8);
            writer.WriteStartObject();
            writer.WriteString("append"u8, spec.SystemPromptSnapshot);
            writer.WriteEndObject();
        }

        if (eagerServers.Length > 0)
        {
            writer.WritePropertyName("eagerMcpServers"u8);
            writer.WriteStartArray();
            foreach (string serverName in eagerServers)
            {
                writer.WriteStringValue(serverName);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string[] GetEagerMcpServerNames(IReadOnlyList<McpServerConfig> servers)
    {
        if (servers.Count == 0)
        {
            return [];
        }

        SortedSet<string> names = new(StringComparer.Ordinal);
        foreach (McpServerConfig server in servers)
        {
            if (server.AlwaysLoad && !string.IsNullOrWhiteSpace(server.Name))
            {
                names.Add(server.Name);
            }
        }

        return names.Count == 0 ? [] : [.. names];
    }

    /// <inheritdoc />
    protected override CanonicalToolKind MapCanonicalToolKind(string rawToolName)
    {
        if (string.IsNullOrWhiteSpace(rawToolName))
        {
            return CanonicalToolKind.Unknown;
        }

        return s_toolKindMap.TryGetValue(rawToolName, out CanonicalToolKind kind)
            ? kind
            : base.MapCanonicalToolKind(rawToolName);
    }

    /// <inheritdoc />
    protected override JsonElement ResolveUsageElement(JsonElement container)
    {
        if (container.TryGetProperty("_meta"u8, out JsonElement meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("antigravity"u8, out JsonElement antigravity)
            && antigravity.ValueKind == JsonValueKind.Object
            && antigravity.TryGetProperty("turnUsage"u8, out JsonElement turnUsage)
            && turnUsage.ValueKind == JsonValueKind.Object)
        {
            return turnUsage;
        }

        return base.ResolveUsageElement(container);
    }
}
