using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Importers;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    WriteIndented = true,
    Converters = [typeof(AgentProviderIdStringJsonConverter)])]
[JsonSerializable(typeof(AgentPackage))]
[JsonSerializable(typeof(SkillPackage))]
[JsonSerializable(typeof(CanonicalMcpServer))]
[JsonSerializable(typeof(StdioMcpServer))]
[JsonSerializable(typeof(StreamableHttpMcpServer))]
[JsonSerializable(typeof(LegacySseMcpServer))]
[JsonSerializable(typeof(ModelIntent))]
[JsonSerializable(typeof(SubagentPolicySpec))]
[JsonSerializable(typeof(BudgetSpec))]
[JsonSerializable(typeof(McpToolFilter))]
[JsonSerializable(typeof(CredentialRef))]
[JsonSerializable(typeof(SkillStatusProbe))]
[JsonSerializable(typeof(SkillFileEntry))]
[JsonSerializable(typeof(ToolCapabilityGrant))]
[JsonSerializable(typeof(ToolPolicySpec))]
[JsonSerializable(typeof(CompiledLaunchToolPolicy))]
[JsonSerializable(typeof(ToolchainSpec))]
[JsonSerializable(typeof(InstalledToolchain))]
internal sealed partial class CapabilitiesJsonContext : JsonSerializerContext;
