using AgentSdk.BehaviorTree;

namespace AgentSdk.AotSmoke;

[GeneratedBehaviorTree("""{"id":"aot-smoke-flow","version":"1.0.0","root":{"kind":"sequence","children":[{"kind":"agent","agentSlug":"triage-agent","doneCue":"triage.ready"},{"kind":"gate","gateName":"VerifyGate","passCue":"verify.pass","failCue":"verify.fail"}]}}""")]
internal sealed partial class AotSmokeGeneratedFlow;
