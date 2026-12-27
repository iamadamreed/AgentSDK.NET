using AgentSdk.BehaviorTree;

namespace AgentSdk.AotSmoke;

[GeneratedBehaviorTree("""{"id":"aot-smoke-guarded-flow","version":"1.0.0","root":{"kind":"sequence","children":[{"kind":"agent","agentSlug":"planner","producesArtifacts":["PLAN.md"],"doneCue":"plan.ready"},{"kind":"await","reason":"Approve plan","branches":[{"when":"plan.approve","guard":"budget.remaining_usd >= 1.0 && event.confidence >= 0.75 && artifacts.exists('PLAN.md')","then":"succeed"},{"when":"plan.reject","then":"escalate"}]}]}}""")]
internal sealed partial class AotSmokeGuardedFlow;
