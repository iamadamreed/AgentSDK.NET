using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class MutationAndCoverageGapTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // StatechartEngine
    // -------------------------------------------------------------------------

    [Test]
    public async Task Statechart_InitialState_Guards_And_Context_Updates()
    {
        StatechartEngine engine = new(new Dictionary<string, Func<MachineContext, MachineInput, bool>>(StringComparer.Ordinal)
        {
            ["allow_flag"] = static (_, input) => string.Equals(input.PayloadJson, "ok", StringComparison.Ordinal),
        });

        MachineDefinition def = BuildGuardTestDefinition();

        MachineState state = engine.CreateInitialState(def, initialBudgetUsd: 3m, initialVariables: new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v" });
        await Assert.That(state.ActiveLeafIds).Contains("a");
        await Assert.That(state.Context.Variables["k"]).IsEqualTo("v");

        await Assert.That(engine.Step(def, state, new("UNKNOWN")).WasRejected).IsTrue();
        await Assert.That(engine.Step(def, state, new("BAD_GUARD")).RejectionReason).Contains("not registered");
        await Assert.That(engine.Step(def, state, new("GO")).RejectionReason).Contains("Insufficient budget");

        MachineState funded = state with { Context = state.Context with { RemainingBudgetUsd = 10m } };
        await Assert.That(engine.Step(def, funded, new("GO")).RejectionReason).Contains("Missing required artifact");
        await Assert.That(engine.Step(def, funded, new("GO", AddedArtifacts: ["PLAN.md"])).RejectionReason).Contains("Required gate");
        await Assert.That(engine.Step(def, funded, new("GO", AddedArtifacts: ["PLAN.md"], PassedGateName: "lint", PayloadJson: "no")).RejectionReason).Contains("returned false");

        // Retry limit: first accepted, second rejected
        MachineTransitionResult r1 = engine.Step(def, funded, new("RETRY"));
        await Assert.That(r1.WasRejected).IsFalse();
        await Assert.That(r1.NextState.Context.RetryCounts["rk"]).IsEqualTo(1);
        MachineTransitionResult r2 = engine.Step(def, r1.NextState, new("RETRY"));
        await Assert.That(r2.WasRejected).IsTrue();
        await Assert.That(r2.RejectionReason).Contains("Retry limit reached");

        // Accepted transition deducts input cost + transition cost and marks completed
        MachineTransitionResult ok = engine.Step(def, funded, new("GO", PayloadJson: "ok", AddedArtifacts: ["PLAN.md"], PassedGateName: "lint", CostSpentUsd: 1m));
        await Assert.That(ok.WasRejected).IsFalse();
        await Assert.That(ok.NextState.IsCompleted).IsTrue();
        await Assert.That(ok.NextState.Context.RemainingBudgetUsd).IsEqualTo(7m);
        await Assert.That(ok.NextState.Context.PassedGates).Contains("final");
        await Assert.That(ok.NextState.Context.PresentArtifacts).Contains("DONE.md");

        // Completed machine rejects further steps and has no legal events
        await Assert.That(engine.Step(def, ok.NextState, new("RETRY")).RejectionReason).Contains("already completed");
        await Assert.That(engine.GetLegalEvents(def, ok.NextState).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Statechart_Fallback_Transition_And_EvaluateChoice_And_LegalEvents()
    {
        StatechartEngine engine = new();
        MachineDefinition def = new()
        {
            Id = "choice-machine",
            Version = "1",
            InitialStateId = "idle",
            States = new Dictionary<string, StateNode>(StringComparer.Ordinal)
            {
                ["idle"] = new() { Id = "idle", Kind = StateNodeKind.Atomic },
                ["working"] = new() { Id = "working", Kind = StateNodeKind.Atomic },
                ["Parked"] = new() { Id = "Parked", Kind = StateNodeKind.Atomic },
            },
            Transitions =
            [
                new() { EventName = "NEXT", SourceStateId = "idle", TargetStateId = "working", Guard = new() { RequiredArtifacts = ["missing"] } },
                new() { EventName = "NEXT", SourceStateId = "idle", TargetStateId = "working" },
                new() { EventName = "BLOCKED", SourceStateId = "idle", TargetStateId = "working", Guard = new() { RequiredArtifacts = ["nope"] } },
            ],
        };

        MachineState state = engine.CreateInitialState(def);
        IReadOnlyList<string> legal = engine.GetLegalEvents(def, state);
        await Assert.That(legal).Contains("NEXT");
        await Assert.That(legal).Contains("PARK");
        await Assert.That(legal).DoesNotContain("BLOCKED");

        ChoiceEvaluationResult rejected = engine.EvaluateChoice(def, state, new("BLOCKED"));
        await Assert.That(rejected.Accepted).IsFalse();
        await Assert.That(rejected.NextStateId).IsNull();

        ChoiceEvaluationResult accepted = engine.EvaluateChoice(def, state, new("NEXT"));
        await Assert.That(accepted.Accepted).IsTrue();
        await Assert.That(accepted.NextStateId).IsEqualTo("working");

        // Resume when not parked fails
        await Assert.That(engine.Step(def, state, new("RESUME")).RejectionReason).Contains("not parked");

        // Global park/resume with Parked node defined
        ChoiceEvaluationResult parked = engine.EvaluateChoice(def, state, new("PARK"));
        await Assert.That(parked.Accepted).IsTrue();
        await Assert.That(parked.NextStateId).IsEqualTo("Parked");

        MachineTransitionResult parkRes = engine.Step(def, state, new("PARK"));
        await Assert.That(parkRes.Effects.Count).IsEqualTo(1);
        await Assert.That(parkRes.Effects[0] is ParkForHumanEffect).IsTrue();
        IReadOnlyList<string> parkedLegal = engine.GetLegalEvents(def, parkRes.NextState);
        await Assert.That(parkedLegal.Count).IsEqualTo(1);
        await Assert.That(parkedLegal[0]).IsEqualTo("RESUME");
        await Assert.That(engine.Step(def, parkRes.NextState, new("NEXT")).RejectionReason).Contains("parked");

        MachineTransitionResult resumed = engine.Step(def, parkRes.NextState, new("RESUME"));
        await Assert.That(resumed.WasRejected).IsFalse();
        await Assert.That(resumed.NextState.ActiveLeafIds).Contains("idle");
    }

    [Test]
    public async Task Statechart_Parallel_Done_Fallback_Shallow_Deep_History_And_Resume_Edge_Cases()
    {
        StatechartEngine engine = new();
        MachineDefinition def = BuildParallelHistoryDefinition();

        MachineState state = engine.CreateInitialState(def);
        await Assert.That(state.ActiveLeafIds).Contains("r1_a");
        await Assert.That(state.ActiveLeafIds).Contains("r2_a");
        await Assert.That(engine.GetLegalEvents(def, state)).DoesNotContain("@done.par");

        // Advance r1 -> r1_b, interrupt to hold (records shallow+deep history), return via deep history
        state = engine.Step(def, state, new("ADV_1")).NextState;
        state = engine.Step(def, state, new("HOLD")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("hold");

        MachineState restoredDeep = engine.Step(def, state, new("RESTORE_DEEP")).NextState;
        await Assert.That(restoredDeep.ActiveLeafIds).Contains("r1_b");
        await Assert.That(restoredDeep.ActiveLeafIds).Contains("r2_a");

        // Finish both regions -> automatic "done" fallback transition fires
        restoredDeep = engine.Step(def, restoredDeep, new("FINISH_1")).NextState;
        await Assert.That(restoredDeep.ActiveLeafIds).Contains("r1_done");
        await Assert.That(restoredDeep.ActiveLeafIds).Contains("r2_a");

        MachineTransitionResult completed = engine.Step(def, restoredDeep, new("FINISH_2"));
        await Assert.That(completed.NextState.ActiveLeafIds).Contains("after");
        await Assert.That(completed.NextState.IsCompleted).IsTrue();

        // Resume with missing deep history but valid ParkedFromStateId resolves entry leaves
        MachineState missingHist = state with
        {
            ParkedFromStateId = "r1",
            DeepHistory = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal),
        };
        MachineTransitionResult fallbackResume = engine.Step(def, missingHist, new("RESUME"));
        await Assert.That(fallbackResume.WasRejected).IsFalse();
        await Assert.That(fallbackResume.NextState.ActiveLeafIds).Contains("r1_a");

        // Resume with unknown ParkedFromStateId rejects
        MachineState badPark = missingHist with { ParkedFromStateId = "ghost" };
        await Assert.That(engine.Step(def, badPark, new("RESUME")).RejectionReason).Contains("no saved history");
    }

    [Test]
    public async Task Statechart_ShallowHistory_Reenters_Child_Initial_And_Missing_State_Fallback()
    {
        StatechartEngine engine = new();
        MachineDefinition def = new()
        {
            Id = "hist-machine",
            Version = "1",
            InitialStateId = "parent",
            States = new Dictionary<string, StateNode>(StringComparer.Ordinal)
            {
                ["parent"] = new() { Id = "parent", Kind = StateNodeKind.Compound, InitialChildId = "sub", ChildIds = ["sub", "sh"] },
                ["sub"] = new() { Id = "sub", Kind = StateNodeKind.Compound, InitialChildId = "s1", ParentId = "parent", ChildIds = ["s1", "s2"] },
                ["s1"] = new() { Id = "s1", Kind = StateNodeKind.Atomic, ParentId = "sub" },
                ["s2"] = new() { Id = "s2", Kind = StateNodeKind.Atomic, ParentId = "sub" },
                ["sh"] = new() { Id = "sh", Kind = StateNodeKind.ShallowHistory, ParentId = "parent" },
                ["out"] = new() { Id = "out", Kind = StateNodeKind.Atomic },
            },
            Transitions =
            [
                new() { EventName = "STEP", SourceStateId = "s1", TargetStateId = "s2" },
                new() { EventName = "LEAVE", SourceStateId = "parent", TargetStateId = "out" },
                new() { EventName = "BACK", SourceStateId = "out", TargetStateId = "sh" },
            ],
        };

        MachineState state = engine.CreateInitialState(def);
        state = engine.Step(def, state, new("STEP")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("s2");

        // Leave parent -> shallow history saves direct child "sub" (not leaf "s2")
        state = engine.Step(def, state, new("LEAVE")).NextState;
        state = engine.Step(def, state, new("BACK")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("s1");

        // Unknown initial state ID falls back to adding the raw ID
        MachineDefinition unknownDef = new()
        {
            Id = "u",
            Version = "1",
            InitialStateId = "ghost",
            States = new Dictionary<string, StateNode>(StringComparer.Ordinal),
            Transitions = [],
        };
        MachineState unknownState = engine.CreateInitialState(unknownDef);
        await Assert.That(unknownState.ActiveLeafIds).Contains("ghost");
        await Assert.That(unknownState.IsCompleted).IsFalse();
    }

    // -------------------------------------------------------------------------
    // DiffRatchetStageGate
    // -------------------------------------------------------------------------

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

        // Protected path in diff header overrides retryable secret finding -> FailedTerminal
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
        // Construct synthetic dummy tokens at runtime so secret scanners never flag this test file.
        string bearerReal = string.Concat("Bearer ", "AbCdEfGhIjKlMnOpQrStUvWxYz012345");
        string bearerPlaceholder = string.Concat("Bearer ", "YOUR_TOKEN_PLACEHOLDER_1234567890");
        string awsDummy = string.Concat("AKIA", "1234567890ABCDEF");
        string ghDummy = string.Concat("ghp_", new string('a', 32));
        string skDummy = string.Concat("sk-", new string('b', 22));

        // Removed and context lines with secrets must NOT trigger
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
        await Assert.That(fail.Findings[0].Line).IsEqualTo(1);
    }

    [Test]
    public async Task DiffRatchet_Deleted_Tests_And_Suppression_Ratchet_Boundaries()
    {
        DiffRatchetStageGate gate = new();

        // Net 0 ratchet (1 added, 1 removed) must PASS
        string neutral = string.Join(
            "\n",
            "diff --git a/src/a.cs b/src/a.cs",
            "@@ -1,3 +1,3 @@",
            "-#pragma warning disable CS0168",
            "+#pragma warning disable CS0219",
            "-[SuppressMessage(\"a\", \"b\")]",
            "+[SuppressMessage(\"a\", \"c\")]",
            "-[Skip]",
            "+[Test(Skip = \"temp\")]");
        GateVerdict neutralVerdict = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", CandidateDiffText = neutral }).ConfigureAwait(false);
        await Assert.That(neutralVerdict.Status).IsEqualTo(GateStatus.Passed);

        // Net +1 ratchet + deleted *Tests.cs (both headers deduplicated) + non-test deleted ignored
        string failing = string.Join(
            "\n",
            "diff --git a/tests/FooTests.cs b/tests/FooTests.cs",
            "deleted file mode 100644",
            "--- a/tests/FooTests.cs",
            "+++ /dev/null",
            "diff --git a/src/Helper.cs b/src/Helper.cs",
            "deleted file mode 100644",
            "--- a/src/Helper.cs",
            "+++ /dev/null",
            "diff --git a/src/b.cs b/src/b.cs",
            "@@ -1,1 +1,4 @@",
            " // ctx",
            "+#pragma warning disable CS0168",
            "+[SuppressMessage(\"Cat\", \"ID\")]",
            "+[Fact(Skip = \"why\")]");

        GateVerdict fail = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", CandidateDiffText = failing }).ConfigureAwait(false);
        await Assert.That(fail.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(fail.Findings.Count(static f => string.Equals(f.Check, "diff.deleted_test", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(fail.Findings.Count(static f => string.Equals(f.Check, "diff.pragma_disable", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(fail.Findings.Count(static f => string.Equals(f.Check, "diff.suppress_message", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(fail.Findings.Count(static f => string.Equals(f.Check, "diff.skip_attribute", StringComparison.Ordinal))).IsEqualTo(1);

        // Disabled flags allow everything
        DiffRatchetStageGate permissive = new(rejectSuppressionGrowth: false, rejectDeletedTests: false, rejectSecrets: false);
        GateVerdict allowed = await permissive.EvaluateAsync(new() { WorkingDirectory = "/w", CandidateDiffText = failing }).ConfigureAwait(false);
        await Assert.That(allowed.Status).IsEqualTo(GateStatus.Passed);
    }

    // -------------------------------------------------------------------------
    // ArtifactSchemaStageGate
    // -------------------------------------------------------------------------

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
    public async Task ArtifactSchema_Valid_And_All_Constraint_Violations()
    {
        const string schema = """
            {
              "type": "object",
              "required": ["name", "status", "count"],
              "properties": {
                "name": { "type": "string", "minLength": 3 },
                "status": { "type": ["string", "null"], "enum": ["ok", "warn", null] },
                "count": { "type": "integer", "minimum": 1 },
                "flag": { "type": "boolean" },
                "ratio": { "type": "number" },
                "tags": { "type": "array", "items": { "type": "string" } }
              }
            }
            """;

        InMemoryArtifactStore store = new();
        await store.WriteAsync("s1", "good.json", "application/json", """{"name":"abc","status":"ok","count":1,"flag":true,"ratio":0.5,"tags":["x"]}""").ConfigureAwait(false);
        await store.WriteAsync("s1", "bad.json", "application/json", """{"name":"ab","status":"err","count":0,"flag":"no","ratio":1,"tags":[5]}""").ConfigureAwait(false);

        ArtifactSchemaStageGate goodGate = new("good", [new ArtifactSchemaRule { ArtifactName = "good.json", JsonSchema = schema }]);
        await Assert.That((await goodGate.EvaluateAsync(new() { WorkingDirectory = "/w", ArtifactStore = store, ArtifactScope = "s1" }).ConfigureAwait(false)).Status).IsEqualTo(GateStatus.Passed);

        ArtifactSchemaStageGate badGate = new("bad", [new ArtifactSchemaRule { ArtifactName = "bad.json", JsonSchema = schema }]);
        GateVerdict bad = await badGate.EvaluateAsync(new() { WorkingDirectory = "/w", ArtifactStore = store, ArtifactScope = "s1" }).ConfigureAwait(false);
        await Assert.That(bad.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(bad.Findings.Any(static f => string.Equals(f.Check, "artifact.schema_min_length", StringComparison.Ordinal))).IsTrue();
        await Assert.That(bad.Findings.Any(static f => string.Equals(f.Check, "artifact.schema_enum", StringComparison.Ordinal))).IsTrue();
        await Assert.That(bad.Findings.Any(static f => string.Equals(f.Check, "artifact.schema_minimum", StringComparison.Ordinal))).IsTrue();
        await Assert.That(bad.Findings.Count(static f => string.Equals(f.Check, "artifact.schema_type", StringComparison.Ordinal))).IsEqualTo(2);

        // Missing required property + float rejected for integer + union type mismatch
        await store.WriteAsync("s1", "req.json", "application/json", """{"count":1.5,"status":42}""").ConfigureAwait(false);
        ArtifactSchemaStageGate reqGate = new("req", [new ArtifactSchemaRule { ArtifactName = "req.json", JsonSchema = schema }]);
        GateVerdict reqVerdict = await reqGate.EvaluateAsync(new() { WorkingDirectory = "/w", ArtifactStore = store, ArtifactScope = "s1" }).ConfigureAwait(false);
        await Assert.That(reqVerdict.Findings.Any(static f => string.Equals(f.Check, "artifact.schema_required", StringComparison.Ordinal))).IsTrue();
        await Assert.That(reqVerdict.Findings.Count(static f => string.Equals(f.Check, "artifact.schema_type", StringComparison.Ordinal))).IsEqualTo(2);
    }

    // -------------------------------------------------------------------------
    // CrossModelReviewStageGate
    // -------------------------------------------------------------------------

    [Test]
    public async Task CrossModelReview_Enforces_Independence_TurnOutcome_Parse_And_Findings()
    {
        StubAgentClient client = new();
        CrossModelReviewStageGate gate = new("review", client, AgentProviderId.Antigravity);

        // Missing builder provider -> FailedTerminal
        GateVerdict missing = await gate.EvaluateAsync(new() { WorkingDirectory = "/w" }).ConfigureAwait(false);
        await Assert.That(missing.Status).IsEqualTo(GateStatus.FailedTerminal);

        // Same provider (case-insensitive) -> FailedTerminal
        GateVerdict same = await gate.EvaluateAsync(new() { WorkingDirectory = "/w", BuilderProvider = new AgentProviderId("ANTIGRAVITY") }).ConfigureAwait(false);
        await Assert.That(same.Status).IsEqualTo(GateStatus.FailedTerminal);

        StageGateContext validCtx = new() { WorkingDirectory = "/w", BuilderProvider = AgentProviderId.Claude };

        // Non-success turn outcome -> FailedRetryable
        client.NextTurn = MakeTurn(TurnOutcome.Error, "{}");
        await Assert.That((await gate.EvaluateAsync(validCtx).ConfigureAwait(false)).Status).IsEqualTo(GateStatus.FailedRetryable);

        // Invalid JSON -> FailedRetryable
        client.NextTurn = MakeTurn(TurnOutcome.Success, "not json");
        GateVerdict badJson = await gate.EvaluateAsync(validCtx).ConfigureAwait(false);
        await Assert.That(badJson.Findings[0].Check).IsEqualTo("review.parse");

        // Approved=true overridden by error finding
        client.NextTurn = MakeTurn(TurnOutcome.Success, """{"approved":true,"findings":[{"check":"sec","severity":"ERROR","message":"bug"}]}""");
        GateVerdict overridden = await gate.EvaluateAsync(validCtx).ConfigureAwait(false);
        await Assert.That(overridden.Status).IsEqualTo(GateStatus.FailedRetryable);

        // Approved=false with empty findings emits review.rejected
        client.NextTurn = MakeTurn(TurnOutcome.Success, """{"approved":false,"summary":"nope"}""");
        GateVerdict rejected = await gate.EvaluateAsync(validCtx).ConfigureAwait(false);
        await Assert.That(rejected.Findings[0].Check).IsEqualTo("review.rejected");

        // Markdown-fenced JSON with Approved=true and warning finding passes
        client.NextTurn = MakeTurn(TurnOutcome.Success, "```json\n{\"approved\":true,\"findings\":[{\"check\":\"style\",\"severity\":\"warning\",\"message\":\"nit\"}]}\n```");
        GateVerdict passed = await gate.EvaluateAsync(validCtx).ConfigureAwait(false);
        await Assert.That(passed.Status).IsEqualTo(GateStatus.Passed);
    }

    // -------------------------------------------------------------------------
    // AgentGovernor
    // -------------------------------------------------------------------------

    [Test]
    public async Task AgentGovernor_AuthorizeMessage_And_ResetHopCount()
    {
        AgentGovernor gov = new(new GovernorPolicy
        {
            MaxDepth = 2,
            MaxHops = 3,
            AllowSelfSend = false,
            AllowedPeerSlugs = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                ["lead"] = new HashSet<string>(["worker"], StringComparer.Ordinal),
            },
        });

        AgentPackage lead = CreateAgent("lead", AgentProviderId.Claude);
        GovernedEnvelope valid = new("m1", new RunId("run-1"), new SessionId("s1"), "lead", new SessionId("s2"), "worker", Depth: 2, HopCount: 2, RemainingBudgetUsd: 0.01m, "hi", BaseTime);

        await Assert.That(gov.AuthorizeMessage(valid, lead).Allowed).IsTrue();
        await Assert.That(gov.AuthorizeMessage(valid with { FromAgentSlug = "spoof" }, lead).DenialReason).Contains("Provenance mismatch");
        await Assert.That(gov.AuthorizeMessage(valid with { ToAgentSlug = " " }, lead).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeMessage(valid with { ToSession = valid.FromSession }, lead).DenialReason).Contains("Self-send");
        await Assert.That(gov.AuthorizeMessage(valid with { Depth = -1 }, lead).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeMessage(valid with { Depth = 3 }, lead).DenialReason).Contains("maximum allowed depth");
        await Assert.That(gov.AuthorizeMessage(valid with { HopCount = -1 }, lead).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeMessage(valid with { HopCount = 3 }, lead).DenialReason).Contains("maximum allowed hops");
        await Assert.That(gov.AuthorizeMessage(valid with { RemainingBudgetUsd = 0m }, lead).DenialReason).Contains("must be positive");
        await Assert.That(gov.AuthorizeMessage(valid with { ToAgentSlug = "stranger" }, lead).DenialReason).Contains("roster ACL");

        GovernedEnvelope reset = AgentGovernor.ResetHopCountForStageOrHuman(valid);
        await Assert.That(reset.HopCount).IsEqualTo(0);
        await Assert.That(reset.MessageId).IsEqualTo(valid.MessageId);
        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHuman(null!)).ThrowsExactly<ArgumentNullException>();
    }

    [Test]
    public async Task AgentGovernor_AuthorizeSpawn_Bounds_CrossModel_And_Budget_Carving()
    {
        AgentGovernor gov = new(new GovernorPolicy { MaxDepth = 3, MaxFanOut = 2 });
        AgentPackage parent = CreateAgent("lead", AgentProviderId.Claude, maxDepth: 2, maxCost: 5m, allowCrossModel: false, allowedSubagents: ["worker", "other"]);
        AgentPackage sameProvider = CreateAgent("worker", AgentProviderId.Claude);
        AgentPackage crossProvider = CreateAgent("other", AgentProviderId.Antigravity);
        SessionId sid = new("s1");

        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, currentDepth: 1, activeFanOut: 1, requestedBudgetUsd: 5m).Allowed).IsTrue();
        await Assert.That(gov.AuthorizeSpawn(sid, parent with { Subagents = new() { AllowDelegation = false } }, sameProvider, 0, 0, 1m).DenialReason).Contains("not permitted to delegate");
        await Assert.That(gov.AuthorizeSpawn(sid, parent, crossProvider, 0, 0, 1m).DenialReason).Contains("Cross-model delegation");
        await Assert.That(gov.AuthorizeSpawn(sid, parent, CreateAgent("unlisted", AgentProviderId.Claude), 0, 0, 1m).DenialReason).Contains("not allowed to spawn");
        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, -1, 0, 1m).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, 2, 0, 1m).DenialReason).Contains("maximum depth 2");
        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, 0, -1, 1m).Allowed).IsFalse();
        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, 0, 2, 1m).DenialReason).Contains("maximum allowed fan-out");
        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, 0, 0, 0m).DenialReason).Contains("must be positive");
        await Assert.That(gov.AuthorizeSpawn(sid, parent, sameProvider, 0, 0, 5.01m).DenialReason).Contains("exceeds parent max cost");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static MachineDefinition BuildGuardTestDefinition() => new()
    {
        Id = "guard-machine",
        Version = "1",
        InitialStateId = "root",
        States = new Dictionary<string, StateNode>(StringComparer.Ordinal)
        {
            ["root"] = new() { Id = "root", Kind = StateNodeKind.Compound, ChildIds = ["a", "done"] },
            ["a"] = new() { Id = "a", Kind = StateNodeKind.Atomic, ParentId = "root" },
            ["done"] = new() { Id = "done", Kind = StateNodeKind.Final, ParentId = "root" },
        },
        Transitions =
        [
            new()
            {
                EventName = "GO", SourceStateId = "a", TargetStateId = "done",
                Guard = new TransitionGuardSpec
                {
                    MinRemainingBudgetUsd = 5m,
                    RequiredArtifacts = ["PLAN.md"],
                    RequiredPassedGates = ["lint"],
                    CustomGuardName = "allow_flag",
                },
                BudgetCostUsd = 2m,
                IncrementRetryKey = "r",
                MarkGatePassed = "final",
                RequiredArtifactAdded = "DONE.md",
            },
            new() { EventName = "BAD_GUARD", SourceStateId = "a", TargetStateId = "done", Guard = new() { CustomGuardName = "missing" } },
            new() { EventName = "RETRY", SourceStateId = "a", TargetStateId = "a", IncrementRetryKey = "rk", Guard = new() { MaxRetries = 1 } },
        ],
    };

    private static MachineDefinition BuildParallelHistoryDefinition() => new()
    {
        Id = "par-hist",
        Version = "1",
        InitialStateId = "par",
        States = new Dictionary<string, StateNode>(StringComparer.Ordinal)
        {
            ["par"] = new() { Id = "par", Kind = StateNodeKind.Parallel, ChildIds = ["r1", "r2"] },
            ["r1"] = new() { Id = "r1", Kind = StateNodeKind.Compound, InitialChildId = "r1_a", ParentId = "par", ChildIds = ["r1_a", "r1_b", "r1_done"] },
            ["r1_a"] = new() { Id = "r1_a", Kind = StateNodeKind.Atomic, ParentId = "r1" },
            ["r1_b"] = new() { Id = "r1_b", Kind = StateNodeKind.Atomic, ParentId = "r1" },
            ["r1_done"] = new() { Id = "r1_done", Kind = StateNodeKind.Final, ParentId = "r1" },
            ["r2"] = new() { Id = "r2", Kind = StateNodeKind.Compound, InitialChildId = "r2_a", ParentId = "par", ChildIds = ["r2_a", "r2_done"] },
            ["r2_a"] = new() { Id = "r2_a", Kind = StateNodeKind.Atomic, ParentId = "r2" },
            ["r2_done"] = new() { Id = "r2_done", Kind = StateNodeKind.Final, ParentId = "r2" },
            ["par_deep"] = new() { Id = "par_deep", Kind = StateNodeKind.DeepHistory, ParentId = "par" },
            ["hold"] = new() { Id = "hold", Kind = StateNodeKind.Atomic },
            ["after"] = new() { Id = "after", Kind = StateNodeKind.Final },
        },
        Transitions =
        [
            new() { EventName = "ADV_1", SourceStateId = "r1_a", TargetStateId = "r1_b" },
            new() { EventName = "FINISH_1", SourceStateId = "r1_b", TargetStateId = "r1_done" },
            new() { EventName = "FINISH_2", SourceStateId = "r2_a", TargetStateId = "r2_done" },
            new() { EventName = "HOLD", SourceStateId = "par", TargetStateId = "hold" },
            new() { EventName = "RESTORE_DEEP", SourceStateId = "hold", TargetStateId = "par_deep" },
            new() { EventName = "done", SourceStateId = "par", TargetStateId = "after" },
        ],
    };

    private static TurnResult MakeTurn(TurnOutcome outcome, string responseText) => new()
    {
        SessionId = new SessionId("rev-1"),
        TurnId = "t1",
        SendKey = "k1",
        Outcome = outcome,
        ResponseText = responseText,
    };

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

    private sealed class StubAgentClient : IAgentClient
    {
        public TurnResult NextTurn { get; set; } = MakeTurn(TurnOutcome.Success, """{"approved":true}""");

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentRunResult(NextTurn, new SessionSnapshot
            {
                SessionId = NextTurn.SessionId,
                Provider = request.Session.ProviderOverride ?? AgentProviderId.Antigravity,
            }));

        public Task<IAgentSession> CreateSessionAsync(AgentSessionOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IAgentSession> AttachSessionAsync(SessionId sessionId, SessionAttachOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IAgentSession> ForkSessionAsync(SessionId sourceSessionId, SessionForkOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<AgentEvent> StreamRunAsync(AgentRunRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(SessionFilter? filter = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
