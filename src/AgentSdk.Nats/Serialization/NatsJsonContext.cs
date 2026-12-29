using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Mcp;
using AgentSdk.Nats.Accounts;
using AgentSdk.Nats.Collaboration;
using AgentSdk.Nats.Orchestration;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Security;
using AgentSdk.Nats.Services;
using AgentSdk.StageGates;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// AOT-safe source-generated JSON serialization context for all <c>AgentSdk.Nats</c> wire DTOs,
/// capability definitions, and work-queue contracts.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(NatsRpcError))]
[JsonSerializable(typeof(NatsSessionCreateRequest))]
[JsonSerializable(typeof(NatsSessionCreateResponse))]
[JsonSerializable(typeof(NatsSessionSnapshotResponse))]
[JsonSerializable(typeof(NatsSessionSendRequest))]
[JsonSerializable(typeof(NatsSessionSendResponse))]
[JsonSerializable(typeof(SessionForkOptionsDto))]
[JsonSerializable(typeof(NatsSessionControlRequest))]
[JsonSerializable(typeof(NatsSessionControlResponse))]
[JsonSerializable(typeof(NatsClientLiveEnvelope))]
[JsonSerializable(typeof(NatsWorkerHeartbeatRecord))]
[JsonSerializable(typeof(NatsArtifactEnvelope))]
[JsonSerializable(typeof(NatsJsMaxDeliverAdvisory))]
[JsonSerializable(typeof(NatsQuotaRecord))]
[JsonSerializable(typeof(NatsWorkItemEnvelope))]
[JsonSerializable(typeof(SessionSnapshot))]
[JsonSerializable(typeof(SessionSummary))]
[JsonSerializable(typeof(List<SessionSummary>))]
[JsonSerializable(typeof(SessionFilter))]
[JsonSerializable(typeof(TurnResult))]
[JsonSerializable(typeof(TurnDiagnostics))]
[JsonSerializable(typeof(TurnUsage))]
[JsonSerializable(typeof(TurnOrigin))]
[JsonSerializable(typeof(BackgroundTasksChangedEvent))]
[JsonSerializable(typeof(BackgroundTaskInfo))]
[JsonSerializable(typeof(BackgroundTaskStatus))]
[JsonSerializable(typeof(IReadOnlyList<BackgroundTaskInfo>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, BackgroundTaskInfo>))]
[JsonSerializable(typeof(IReadOnlyDictionary<AgentProviderId, string>))]
[JsonSerializable(typeof(InteractionResolution))]
[JsonSerializable(typeof(PendingInteraction))]
[JsonSerializable(typeof(ArtifactMetadata))]
[JsonSerializable(typeof(List<ArtifactMetadata>))]
[JsonSerializable(typeof(WorkerNodeInfo))]
[JsonSerializable(typeof(WorkItem))]
[JsonSerializable(typeof(WorkResult))]
[JsonSerializable(typeof(WorkerCapabilityAdvertisement))]
[JsonSerializable(typeof(DeadLetterAdvisory))]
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
[JsonSerializable(typeof(ToolchainSpec))]
[JsonSerializable(typeof(InstalledToolchain))]
[JsonSerializable(typeof(NatsInboxMessage))]
[JsonSerializable(typeof(NatsBarrierState))]
[JsonSerializable(typeof(NatsStatusBroadcast))]
[JsonSerializable(typeof(NatsRunInputEnvelope))]
[JsonSerializable(typeof(NatsRunSnapshotRecord))]
[JsonSerializable(typeof(NatsRunStepOwnershipRecord))]
[JsonSerializable(typeof(NatsHumanGateRecord))]
[JsonSerializable(typeof(HumanQuestionOption))]
[JsonSerializable(typeof(GovernanceRunState))]
[JsonSerializable(typeof(WorkerMicroStats))]
[JsonSerializable(typeof(NatsAccountLeaseRecord))]
[JsonSerializable(typeof(NatsOAuthLockRecord))]
[JsonSerializable(typeof(NatsOAuthUnknownLatchRecord))]
[JsonSerializable(typeof(UndoWindowRecord))]
[JsonSerializable(typeof(TopologyHealthReport))]
[JsonSerializable(typeof(AuthCalloutRequestClaims))]
[JsonSerializable(typeof(AuthCalloutUserClaims))]
[JsonSerializable(typeof(AuthCalloutConnectOptions))]
public sealed partial class NatsJsonContext : JsonSerializerContext;
