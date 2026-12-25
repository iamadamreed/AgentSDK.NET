using System.Text.Json.Serialization;

namespace AgentSdk.Demo.Web;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DemoSseEvent))]
[JsonSerializable(typeof(HostStatusDto))]
[JsonSerializable(typeof(ArenaLaunchRequest))]
[JsonSerializable(typeof(ArenaTurnRequest))]
[JsonSerializable(typeof(ArenaSessionView))]
[JsonSerializable(typeof(IReadOnlyList<ArenaSessionView>))]
[JsonSerializable(typeof(FactoryStartRequest))]
[JsonSerializable(typeof(FactoryDecisionRequest))]
[JsonSerializable(typeof(FactoryRunView))]
[JsonSerializable(typeof(StatechartMetadataDto))]
[JsonSerializable(typeof(ApiErrorDto))]
[JsonSerializable(typeof(RedTeamCheckDto))]
[JsonSerializable(typeof(RedTeamSuiteResultDto))]
[JsonSerializable(typeof(HolderRecoveryStepDto))]
[JsonSerializable(typeof(HolderRecoveryResultDto))]
[JsonSerializable(typeof(AccountSlotViewDto))]
[JsonSerializable(typeof(AccountPoolDashboardDto))]
[JsonSerializable(typeof(AccountPoolActionRequest))]
internal sealed partial class DemoJsonContext : JsonSerializerContext;
