using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Source-generated System.Text.Json serialization context for all holder metadata, journal, and IPC payloads.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(HolderMetadata))]
[JsonSerializable(typeof(HolderLaunchSpec))]
[JsonSerializable(typeof(HolderCredentialSpec))]
[JsonSerializable(typeof(HolderIpcCommand))]
[JsonSerializable(typeof(HolderIpcMessage))]
[JsonSerializable(typeof(ProcessExitInfo))]
[JsonSerializable(typeof(ProcessIdentity))]
[JsonSerializable(typeof(ProcessContainmentPolicy))]
[JsonSerializable(typeof(ProcessResourceLimits))]
internal sealed partial class HolderJsonContext : JsonSerializerContext;
