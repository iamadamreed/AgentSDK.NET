using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using AgentSdk.Testing;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class MutationAndCoverageGapTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task BehaviorTree_Guards_Budget_Artifacts_And_EvaluateChoice()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "guard-bt",
            Bt.Await(
                reason: "gate decision",
                id: "dec",
                counts: Bt.Counts(("rk", Bt.Count(1, CountScope.Node, FlowDirective.Escalate))),
                branches:
                [
                    Bt.When(
                        "GO",
                        FlowDirective.Complete,
                        guard: "budget.remaining_usd >= 5",
                        requiredArtifact: "PLAN.md",
                        requiresGates: ["lint"],
                        budgetCostUsd: 2m,
                        markGatePassed: "final"),
                    Bt.When("RETRY", FlowDirective.Retry, spends: ["rk"]),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(def, initialBudgetUsd: 3m);

        ChoiceEvaluationResult lowBudget = engine.EvaluateChoice(def, state, new BehaviorInput("GO"));
        await Assert.That(lowBudget.Accepted).IsFalse();
        await Assert.That(lowBudget.LegalCues).Contains("RETRY");

        BehaviorState funded = state with { RemainingBudgetUsd = 10m };
        await Assert.That(engine.Step(def, funded, new BehaviorInput("GO")).WasRejected).IsTrue();

        BehaviorStepResult<BehaviorState> r1 = engine.Step(def, funded, new BehaviorInput("RETRY"));
        await Assert.That(r1.WasRejected).IsFalse();
        BehaviorStepResult<BehaviorState> r2 = engine.Step(def, r1.NextState, new BehaviorInput("RETRY"));
        await Assert.That(r2.NextState.IsCompleted).IsTrue();
        await Assert.That(r2.Effects.OfType<EscalateEffect>().Count()).IsEqualTo(1);

        BehaviorState ready = funded with
        {
            PassedGates = new HashSet<string>(["lint"], StringComparer.Ordinal),
        };
        BehaviorStepResult<BehaviorState> ok = engine.Step(
            def,
            ready,
            new BehaviorInput("GO", AddedArtifacts: ["PLAN.md"], CostSpentUsd: 1m));
        await Assert.That(ok.WasRejected).IsFalse();
        await Assert.That(ok.NextState.IsCompleted).IsTrue();
        await Assert.That(ok.NextState.PassedGates).Contains("final");
        await Assert.That(ok.NextState.RemainingBudgetUsd).IsEqualTo(7m);
    }

    [Test]
    public async Task DiffRatchet_Clean_Empty_And_ProtectedPath_Terminal()
    {
        FakeTimeProvider time = new(BaseTime);
        DiffRatchetStageGate gate = new(protectedPaths: ["src/security/**"], timeProvider: time);

        await Assert.That(() => new DiffRatchetStageGate(name: "  ")).ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await gate.EvaluateAsync(null!).ConfigureAwait(false))
            .ThrowsExactly<ArgumentNullException>();

        GateVerdict empty = await gate.EvaluateAsync(new() { WorkingDirectory = "/w" }).ConfigureAwait(false);
        await Assert.That(empty.Status).IsEqualTo(GateStatus.Passed);

        string fakeKey = string.Concat("-----BEGIN ", "RSA PRIVATE KEY-----");
        string diff = string.Join(
            "\r\n",
            "diff --git a/src/security/auth.cs b/src/security/auth.cs",
            "--- a/src/security/auth.cs",
            "+++ b/src/security/auth.cs",
            "@@ -1,1 +1,2 @@",
            " // ok",
            string.Concat("+var k = \"", fakeKey, "\";"));

        GateVerdict verdict = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", CandidateDiffText = diff }).ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedTerminal);
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "diff.protected_path", StringComparison.Ordinal))).IsTrue();
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "diff.secret_private_key", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DiffRatchet_Secrets_Only_On_Added_Lines_And_Ignores_Placeholders()
    {
        DiffRatchetStageGate gate = new();
        string bearerReal = string.Concat("Bearer ", "AbCdEfGhIjKlMnOpQrStUvWxYz012345");
        string bearerPlaceholder = string.Concat("Bearer ", "YOUR_TOKEN_PLACEHOLDER_1234567890");
        string awsDummy = string.Concat("AKIA", "1234567890ABCDEF");
        string ghDummy = string.Concat("ghp_", new string('a', 32));
        string skDummy = string.Concat("sk-", new string('b', 22));

        string removedOnly = string.Join(
            "\n",
            "diff --git a/src/a.cs b/src/a.cs",
            "@@ -1,2 +1,2 @@",
            string.Concat("-", bearerReal),
            string.Concat(" ", awsDummy),
            string.Concat("+", bearerPlaceholder));

        GateVerdict pass = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", CandidateDiffText = removedOnly }).ConfigureAwait(false);
        await Assert.That(pass.Status).IsEqualTo(GateStatus.Passed);

        string added = string.Join(
            "\n",
            "diff --git a/src/a.cs b/src/a.cs",
            "@@ -1,1 +1,4 @@",
            string.Concat("+", bearerReal),
            string.Concat("+", awsDummy),
            string.Concat("+", ghDummy),
            string.Concat("+", skDummy));

        GateVerdict fail = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", CandidateDiffText = added }).ConfigureAwait(false);
        await Assert.That(fail.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(fail.Findings.Count).IsEqualTo(4);
    }

    [Test]
    public async Task ArtifactSchema_Empty_MissingStore_MissingArtifact_And_InvalidJson()
    {
        ArtifactSchemaStageGate empty = new("empty", []);
        await Assert.That((await empty.EvaluateAsync(new() { WorkingDirectory = "/w" }).ConfigureAwait(false)).Status).IsEqualTo(GateStatus.Passed);

        ArtifactSchemaStageGate missingStore = new("req", [new ArtifactSchemaRule { ArtifactName = "a.json" }]);
        GateVerdict noStore = await missingStore.EvaluateAsync(new() { WorkingDirectory = "/w" }).ConfigureAwait(false);
        await Assert.That(noStore.Status).IsEqualTo(GateStatus.FailedTerminal);

        InMemoryArtifactStore store = new();
        await store.WriteAsync("s1", "bad.json", "application/json", "{not-json").ConfigureAwait(false);

        ArtifactSchemaStageGate gate = new("schema", [
            new ArtifactSchemaRule { ArtifactName = "opt.json", Required = false },
            new ArtifactSchemaRule { ArtifactName = "missing.json", Required = true },
            new ArtifactSchemaRule { ArtifactName = "bad.json", JsonSchema = "{}" },
            new ArtifactSchemaRule { ArtifactName = "bad.json", JsonSchema = "{bad-schema" },
        ]);

        GateVerdict verdict = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", ArtifactStore = store, ArtifactScope = "s1" }).ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "artifact.missing", StringComparison.Ordinal))).IsTrue();
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "artifact.json_invalid", StringComparison.Ordinal))).IsTrue();
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "artifact.schema_invalid", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task CrossModelReview_Enforces_Independence_TurnOutcome_Parse_And_Findings()
    {
        FakeAgentClient client = new();
        CrossModelReviewStageGate gate = new("review", client, AgentProviderId.Antigravity);

        GateVerdict missing = await gate.EvaluateAsync(new() { WorkingDirectory = "/w" }).ConfigureAwait(false);
        await Assert.That(missing.Status).IsEqualTo(GateStatus.FailedTerminal);

        GateVerdict same = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", BuilderProvider = new AgentProviderId("ANTIGRAVITY") }).ConfigureAwait(false);
        await Assert.That(same.Status).IsEqualTo(GateStatus.FailedTerminal);

        StageGateContext validCtx = new() { WorkingDirectory = "/w", BuilderProvider = AgentProviderId.Claude };
        EnqueueTurn(client, TurnOutcome.Error, "{}");
        await Assert.That((await gate.EvaluateAsync(validCtx).ConfigureAwait(false)).Status).IsEqualTo(GateStatus.FailedRetryable);

        EnqueueTurn(client, TurnOutcome.Success, "not json");
        GateVerdict badJson = await gate.EvaluateAsync(validCtx).ConfigureAwait(false);
        await Assert.That(badJson.Findings[0].Check).IsEqualTo("review.parse");

        EnqueueTurn(client, TurnOutcome.Success, """{"approved":true,"findings":[{"check":"sec","severity":"ERROR","message":"bug"}]}""");
        await Assert.That((await gate.EvaluateAsync(validCtx).ConfigureAwait(false)).Status).IsEqualTo(GateStatus.FailedRetryable);

        EnqueueTurn(client, TurnOutcome.Success, "```json\n{\"approved\":true,\"findings\":[{\"check\":\"style\",\"severity\":\"warning\",\"message\":\"nit\"}]}\n```");
        await Assert.That((await gate.EvaluateAsync(validCtx).ConfigureAwait(false)).Status).IsEqualTo(GateStatus.Passed);
    }

    [Test]
    public async Task AgentGovernor_AuthorizeMessage_And_AuthorizeSpawn()
    {
        AgentGovernor gov = new(new GovernorPolicy
        {
            MaxDepth = 2,
            MaxHops = 3,
            MaxFanOut = 2,
            AllowSelfSend = false,
            AllowedPeerSlugs = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                ["lead"] = new HashSet<string>(["worker"], StringComparer.Ordinal),
            },
        });

        AgentPackage lead = CreateAgent("lead", AgentProviderId.Claude, maxDepth: 2, maxCost: 5m, allowCrossModel: false, allowedSubagents: ["worker", "other"]);
        GovernedEnvelope valid = new("m1", new RunId("run-1"), new SessionId("s1"), "lead", new SessionId("s2"), "worker", Depth: 2, HopCount: 2, RemainingBudgetUsd: 0.01m, "hi", BaseTime);

        await Assert.That(gov.AuthorizeMessage(valid, lead).Allowed).IsTrue();
        await Assert.That(gov.AuthorizeMessage(valid with { FromAgentSlug = "spoof" }, lead).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeMessage(valid with { ToSession = valid.FromSession }, lead).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeMessage(valid with { HopCount = 3 }, lead).Allowed).IsFalse();
        await Assert.That(AgentGovernor.ResetHopCountForStageOrHuman(valid).HopCount).IsEqualTo(0);

        AgentPackage sameProvider = CreateAgent("worker", AgentProviderId.Claude);
        AgentPackage crossProvider = CreateAgent("other", AgentProviderId.Antigravity);
        await Assert.That(gov.AuthorizeSpawn(new SessionId("s1"), lead, sameProvider, currentDepth: 1, activeFanOut: 1, requestedBudgetUsd: 5m).Allowed).IsTrue();
        await Assert.That(gov.AuthorizeSpawn(new SessionId("s1"), lead, crossProvider, 0, 0, 1m).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeSpawn(new SessionId("s1"), lead, sameProvider, 2, 0, 1m).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeSpawn(new SessionId("s1"), lead, sameProvider, 0, 2, 1m).Allowed).IsFalse();
    }

    private static AgentPackage CreateAgent(
        string slug,
        AgentProviderId provider,
        int maxDepth = 2,
        decimal? maxCost = null,
        bool allowCrossModel = true,
        IReadOnlyList<string>? allowedSubagents = null) => new()
        {
            Slug = slug,
            Version = "1.0",
            DisplayName = slug,
            Description = "test",
            SystemPrompt = "sys",
            Model = new ModelIntent(ModelTier.BalancedCoding, PreferredProvider: provider),
            Tools = new ToolPolicySpec(),
            Subagents = new SubagentPolicySpec
            {
                AllowDelegation = true,
                MaxDepth = maxDepth,
                AllowCrossModelDelegation = allowCrossModel,
                AllowedSubagents = allowedSubagents ?? [],
            },
            Budgets = new BudgetSpec { MaxCostUsd = maxCost },
        };

    private static void EnqueueTurn(FakeAgentClient client, TurnOutcome outcome, string responseText)
    {
        TurnResult turn = new()
        {
            SessionId = new SessionId("rev-1"),
            TurnId = "t1",
            SendKey = "k1",
            Outcome = outcome,
            ResponseText = responseText,
        };
        client.EnqueueRunResult(new AgentRunResult(turn, new SessionSnapshot
        {
            SessionId = turn.SessionId,
            Provider = AgentProviderId.Antigravity,
        }));
    }
}
