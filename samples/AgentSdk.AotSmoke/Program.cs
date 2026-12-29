// AgentSdk.AotSmoke — NativeAOT smoke executable exercising AOT-sensitive Ring 0-2 APIs
// with zero reflection and source-generated JSON serialization.

using AgentSdk.Abstractions.Identifiers;
using AgentSdk.AotSmoke;

DateTimeOffset baseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
SessionId sessionId = new("aot-smoke-session");

CoreSmokeScenarios.VerifyJsonRoundTrip(sessionId, baseTime);
CoreSmokeScenarios.VerifySessionFold(sessionId, baseTime);
CoreSmokeScenarios.VerifyToolPolicyCompiler();
CoreSmokeScenarios.VerifyBehaviorTree();
CoreSmokeScenarios.VerifyGuardedBehaviorTree();
CoreSmokeScenarios.VerifyCustomIdAndSerializerBufferWriter(sessionId, baseTime);
await CoreSmokeScenarios.VerifyMcpToolPackAndHeaderScannerAsync(sessionId).ConfigureAwait(false);
CoreSmokeScenarios.VerifyWorkItemPayloadRoundTrip();
await CoreSmokeScenarios.VerifyDiffRatchetStageGateAsync().ConfigureAwait(false);

await ProcessAndAccountSmokeScenarios.VerifyM5ResilienceAndSecurityAsync().ConfigureAwait(false);
await ProcessAndAccountSmokeScenarios.VerifyM55MultiAccountAsync(baseTime).ConfigureAwait(false);
await ProcessAndAccountSmokeScenarios.VerifyM6HolderAndSandboxAsync(baseTime).ConfigureAwait(false);

NatsSmokeScenarios.VerifyM7NatsAotSmoke(baseTime);
await OssAndProtobufSmokeScenarios.VerifyM8OssAdoptionsAsync().ConfigureAwait(false);
OssAndProtobufSmokeScenarios.VerifyM9ProtobufAotSmoke(baseTime);
await NatsSmokeScenarios.VerifyM11NatsMcpAndMicroAotSmokeAsync().ConfigureAwait(false);
NatsSmokeScenarios.VerifyM12AotSmoke(baseTime);
CoreSmokeScenarios.VerifyPreview3And4CoreAotSmoke(sessionId, baseTime);
NatsSmokeScenarios.VerifyPreview4NatsAotSmoke(baseTime);

await ExtensionsAndHarnessSmokeScenarios.VerifyExtensionsAiAndDiAotSmokeAsync(sessionId, baseTime).ConfigureAwait(false);
ExtensionsAndHarnessSmokeScenarios.VerifyWorkerAndHarnessDriversAotSmoke(sessionId);

Console.WriteLine("AOT smoke passed.");
return 0;
