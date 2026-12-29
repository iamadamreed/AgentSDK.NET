using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Abstractions.Serialization;

/// <summary>
/// AOT-safe source-generated JSON serialization context for core AgentSDK.NET wire contracts.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AgentEvent))]
[JsonSerializable(typeof(SessionStateChangedEvent))]
[JsonSerializable(typeof(TurnEvent))]
[JsonSerializable(typeof(TurnDiagnostics))]
[JsonSerializable(typeof(TranscriptItemEvent))]
[JsonSerializable(typeof(ContentDeltaEvent))]
[JsonSerializable(typeof(ContentDeltaKind))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<AgentProviderId, string>))]
[JsonSerializable(typeof(InteractionRequestedEvent))]
[JsonSerializable(typeof(InteractionResolvedEvent))]
[JsonSerializable(typeof(SendAdmittedEvent))]
[JsonSerializable(typeof(UsageObservedEvent))]
[JsonSerializable(typeof(QuotaObservedEvent))]
[JsonSerializable(typeof(AgentProcessEvent))]
[JsonSerializable(typeof(NoticeEvent))]
[JsonSerializable(typeof(FlowControlEvent))]
[JsonSerializable(typeof(BackgroundTasksChangedEvent))]
[JsonSerializable(typeof(BackgroundTaskInfo))]
[JsonSerializable(typeof(BackgroundTaskStatus))]
[JsonSerializable(typeof(TurnOrigin))]
[JsonSerializable(typeof(IReadOnlyList<BackgroundTaskInfo>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, BackgroundTaskInfo>))]
[JsonSerializable(typeof(UnknownAgentEvent))]
[JsonSerializable(typeof(PromptInput))]
[JsonSerializable(typeof(PromptContentBlock))]
[JsonSerializable(typeof(SessionSnapshot))]
[JsonSerializable(typeof(SessionSummary))]
[JsonSerializable(typeof(TurnResult))]
[JsonSerializable(typeof(TurnUsage))]
[JsonSerializable(typeof(InteractionResolution))]
[JsonSerializable(typeof(ArtifactMetadata))]
[JsonSerializable(typeof(ArtifactEntry))]
[JsonSerializable(typeof(ProcessExitInfo))]
[JsonSerializable(typeof(ProcessIdentity))]
[JsonSerializable(typeof(ProcessReattachRequest))]
[JsonSerializable(typeof(OrphanProcessInfo))]
[JsonSerializable(typeof(SandboxPreflightResult))]
[JsonSerializable(typeof(WorkspaceBundleManifest))]
[JsonSerializable(typeof(SessionCheckpointManifest))]
[JsonSerializable(typeof(AccountQuotaSnapshot))]
[JsonSerializable(typeof(AccountCooldownState))]
[JsonSerializable(typeof(AccountPoolEntry))]
[JsonSerializable(typeof(AccountAuthStatus))]
public sealed partial class AgentSdkJsonContext : JsonSerializerContext;
