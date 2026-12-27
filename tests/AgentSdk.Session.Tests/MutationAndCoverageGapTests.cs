using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Session.Permissions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class MutationAndCoverageGapTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly SessionId TestSessionId = new("sess-gap-1");

    // -------------------------------------------------------------------------
    // CompiledToolPermissionPolicy
    // -------------------------------------------------------------------------

    [Test]
    public async Task Policy_Ctor_And_Request_Validation_And_Cancellation()
    {
        string workspace = CreateWorkspace();
        try
        {
            await Assert.That(() => new CompiledToolPermissionPolicy(null!, workspace))
                .ThrowsExactly<ArgumentNullException>();
            await Assert.That(() => new CompiledToolPermissionPolicy(new ToolPolicySpec(), "   "))
                .ThrowsExactly<ArgumentException>();

            CompiledToolPermissionPolicy policy = new(new ToolPolicySpec(), workspace);
            await Assert.That(async () => await policy.EvaluateAsync(null!).ConfigureAwait(false))
                .ThrowsExactly<ArgumentNullException>();

            using CancellationTokenSource cts = new();
            await cts.CancelAsync().ConfigureAwait(false);
            ToolPermissionRequest req = new("r1", "Read", CanonicalToolKind.FileRead, "{}");
            await Assert.That(async () => await policy.EvaluateAsync(req, cts.Token).ConfigureAwait(false))
                .ThrowsExactly<OperationCanceledException>();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task Policy_Capability_Precedence_And_Provider_Raw_Name_Mapping()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite, ToolCapability.WebFetch, ToolCapability.McpAccess],
                    Denied = [ToolCapability.FileWrite],
                },
                workspace,
                provider: AgentProviderId.Claude);

            // Unknown canonical kind resolved via provider mapping to FileRead (allowed)
            ToolPermissionDecision mappedRead = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Read", CanonicalToolKind.Unknown, """{"file_path":"a.txt"}"""))
                .ConfigureAwait(false);
            await Assert.That(mappedRead.Allowed).IsTrue();

            // Unknown canonical kind mapped to FileWrite (explicitly denied overrides allowed)
            ToolPermissionDecision deniedWrite = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Write", CanonicalToolKind.Unknown, """{"file_path":"a.txt"}"""))
                .ConfigureAwait(false);
            await Assert.That(deniedWrite.Allowed).IsFalse();
            await Assert.That(deniedWrite.Reason).Contains("denied by policy");

            // Not in allowed list
            ToolPermissionDecision notAllowed = await policy
                .EvaluateAsync(new ToolPermissionRequest("r3", "WebSearch", CanonicalToolKind.WebSearch, "{}"))
                .ConfigureAwait(false);
            await Assert.That(notAllowed.Allowed).IsFalse();
            await Assert.That(notAllowed.Reason).Contains("not in the allowed policy list");

            // WebFetch and McpTool pass through once capability is allowed
            ToolPermissionDecision webFetch = await policy
                .EvaluateAsync(new ToolPermissionRequest("r4", "WebFetch", CanonicalToolKind.WebFetch, """{"url":"https://example.invalid"}"""))
                .ConfigureAwait(false);
            ToolPermissionDecision mcp = await policy
                .EvaluateAsync(new ToolPermissionRequest("r5", "mcp__docs__search", CanonicalToolKind.McpTool, "{}"))
                .ConfigureAwait(false);
            await Assert.That(webFetch.Allowed).IsTrue();
            await Assert.That(mcp.Allowed).IsTrue();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task Policy_File_Access_Field_Names_Malformed_Json_And_Glob_Rules()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch],
                    ProtectedPaths = ["   ", "./config/key?.pem", "secrets/**", "a\\b\\*.txt"],
                },
                workspace);

            // Empty / whitespace / non-object / non-string field values allow
            await Assert.That((await policy.EvaluateAsync(new("r1", "Read", CanonicalToolKind.FileRead, "")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await policy.EvaluateAsync(new("r2", "Read", CanonicalToolKind.FileRead, "[]")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await policy.EvaluateAsync(new("r3", "Read", CanonicalToolKind.FileRead, """{"path":123,"file_path":""}""")).ConfigureAwait(false)).Allowed).IsTrue();
            // Workspace root itself is allowed
            await Assert.That((await policy.EvaluateAsync(new("r4", "Glob", CanonicalToolKind.FileSearch, """{"path":"."}""")).ConfigureAwait(false)).Allowed).IsTrue();

            // Malformed JSON fails closed
            ToolPermissionDecision badJson = await policy
                .EvaluateAsync(new("r5", "Read", CanonicalToolKind.FileRead, "{bad"))
                .ConfigureAwait(false);
            await Assert.That(badJson.Allowed).IsFalse();
            await Assert.That(badJson.Reason).Contains("invalid JSON tool input");

            // Alternate field names hit protected globs (?, ./, **, backslash normalization)
            await Assert.That((await policy.EvaluateAsync(new("r6", "Read", CanonicalToolKind.FileRead, """{"filePath":"config/key1.pem"}""")).ConfigureAwait(false)).Allowed).IsFalse();
            await Assert.That((await policy.EvaluateAsync(new("r7", "Read", CanonicalToolKind.FileRead, """{"target_file":"config/key12.pem"}""")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await policy.EvaluateAsync(new("r8", "Read", CanonicalToolKind.FileRead, """{"Path":"secrets/nested/token.txt"}""")).ConfigureAwait(false)).Allowed).IsFalse();
            await Assert.That((await policy.EvaluateAsync(new("r9", "Read", CanonicalToolKind.FileRead, """{"target_file":"a/b/note.txt"}""")).ConfigureAwait(false)).Allowed).IsFalse();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task Policy_File_Access_Absolute_Path_Outside_And_Inside_Workspace()
    {
        string workspace = CreateWorkspace();
        string outside = Path.Combine(Path.GetTempPath(), $"agentsdk-outside-{Guid.NewGuid():N}.txt");
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
                workspace);

            string insideJson = BuildJsonStringObject("file_path", Path.Combine(workspace, "ok.txt"));
            string outsideJson = BuildJsonStringObject("file_path", outside);

            await Assert.That((await policy.EvaluateAsync(new("r1", "Read", CanonicalToolKind.FileRead, insideJson)).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await policy.EvaluateAsync(new("r2", "Read", CanonicalToolKind.FileRead, outsideJson)).ConfigureAwait(false)).Allowed).IsFalse();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task Policy_Shell_Missing_Malformed_Empty_And_Field_Aliases()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy allowlisted = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.ShellExec],
                    AllowedShellPrefixes = ["  ", "git ", "dotnet test"],
                },
                workspace);

            await Assert.That((await allowlisted.EvaluateAsync(new("r1", "Bash", CanonicalToolKind.ShellExec, "")).ConfigureAwait(false)).Allowed).IsFalse();
            await Assert.That((await allowlisted.EvaluateAsync(new("r2", "Bash", CanonicalToolKind.ShellExec, "{bad")).ConfigureAwait(false)).Allowed).IsFalse();
            await Assert.That((await allowlisted.EvaluateAsync(new("r3", "Bash", CanonicalToolKind.ShellExec, """{"other":"x"}""")).ConfigureAwait(false)).Allowed).IsFalse();
            await Assert.That((await allowlisted.EvaluateAsync(new("r4", "Bash", CanonicalToolKind.ShellExec, """{"command":"   "}""")).ConfigureAwait(false)).Allowed).IsFalse();

            // cmd & CommandLine aliases and prefix ending with whitespace
            await Assert.That((await allowlisted.EvaluateAsync(new("r5", "Bash", CanonicalToolKind.ShellExec, """{"cmd":"git diff"}""")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await allowlisted.EvaluateAsync(new("r6", "Bash", CanonicalToolKind.ShellExec, """{"CommandLine":"dotnet test --filter X"}""")).ConfigureAwait(false)).Allowed).IsTrue();

            // Unrestricted shell policy allows empty/missing/blank command but still fails closed on invalid JSON
            CompiledToolPermissionPolicy openShell = new(
                new ToolPolicySpec { Allowed = [ToolCapability.ShellExec] },
                workspace);
            await Assert.That((await openShell.EvaluateAsync(new("r7", "Bash", CanonicalToolKind.ShellExec, "")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await openShell.EvaluateAsync(new("r8", "Bash", CanonicalToolKind.ShellExec, "{}")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await openShell.EvaluateAsync(new("r9", "Bash", CanonicalToolKind.ShellExec, """{"command":"  "}""")).ConfigureAwait(false)).Allowed).IsTrue();
            await Assert.That((await openShell.EvaluateAsync(new("r10", "Bash", CanonicalToolKind.ShellExec, "{bad")).ConfigureAwait(false)).Allowed).IsFalse();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task Policy_Shell_Denied_Patterns_Quotes_Escapes_And_ReadOnly_Safe_Echo()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.ShellExec],
                    AllowedShellPrefixes = ["echo", "git status"],
                    DeniedShellPatterns = ["  ", @"\bforbidden\b"],
                    ReadOnlyWorkspace = true,
                },
                workspace);

            // Denied pattern blocks even if prefix is allowed
            ToolPermissionDecision denied = await policy
                .EvaluateAsync(new("r1", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo forbidden"}"""))
                .ConfigureAwait(false);
            await Assert.That(denied.Allowed).IsFalse();
            await Assert.That(denied.Reason).Contains("denied pattern");

            // Single-quoted chaining/substitution and double-quoted chaining are safe
            await Assert.That((await policy.EvaluateAsync(new("r2", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo 'rm -rf /; $(id) > out'"}""")).ConfigureAwait(false)).Allowed).IsTrue();
            string doubleChained = BuildJsonStringObject("command", "echo \"a;b && c | d\"");
            await Assert.That((await policy.EvaluateAsync(new("r3", "Bash", CanonicalToolKind.ShellExec, doubleChained)).ConfigureAwait(false)).Allowed).IsTrue();

            // Double-quoted substitution is blocked
            string doubleSub = BuildJsonStringObject("command", "echo \"$(whoami)\"");
            await Assert.That((await policy.EvaluateAsync(new("r4", "Bash", CanonicalToolKind.ShellExec, doubleSub)).ConfigureAwait(false)).Allowed).IsFalse();

            // Escaped character outside quotes and inside double quotes
            string escaped = BuildJsonStringObject("command", "echo \\'ok\\'");
            await Assert.That((await policy.EvaluateAsync(new("r5", "Bash", CanonicalToolKind.ShellExec, escaped)).ConfigureAwait(false)).Allowed).IsTrue();

            // Unquoted carriage return chaining is blocked
            string crJson = BuildJsonStringObject("command", "echo ok\rid");
            await Assert.That((await policy.EvaluateAsync(new("r6", "Bash", CanonicalToolKind.ShellExec, crJson)).ConfigureAwait(false)).Allowed).IsFalse();

            // Unquoted redirection and backgrounding/fd-dup characters in read-only workspace fail closed
            await Assert.That((await policy.EvaluateAsync(new("r7", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo hi >> out.txt"}""")).ConfigureAwait(false)).Allowed).IsFalse();
            await Assert.That((await policy.EvaluateAsync(new("r8", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo hi 2>&1"}""")).ConfigureAwait(false)).Allowed).IsFalse();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    // -------------------------------------------------------------------------
    // SessionFold
    // -------------------------------------------------------------------------

    [Test]
    public async Task SessionFold_Validates_Nulls_And_Volatile_And_Sequence_Dedup()
    {
        SessionSnapshot initial = CreateSnapshot();
        NoticeEvent notice = MakeNotice(5, "j2", 2, 3, "n1", "hi", BaseTime.AddSeconds(1));

        await Assert.That(() => SessionFold.Apply(null!, notice)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => SessionFold.Apply(initial, null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => SessionFold.Replay(null!, [])).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => SessionFold.Replay(initial, (IEnumerable<AgentEvent>)null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(SessionFold.Replay(initial, [])).IsEqualTo(initial);

        SessionSnapshot afterDelta = SessionFold.Apply(initial, new ContentDeltaEvent
        {
            SessionId = TestSessionId,
            Sequence = 99,
            JournalEpoch = "j9",
            EventId = "d1",
            ItemId = "i1",
            ByteOffset = 0,
            DeltaText = "abc",
        });
        await Assert.That(afterDelta.LastSequence).IsEqualTo(0UL);

        SessionSnapshot afterNotice = SessionFold.Apply(initial, notice);
        await Assert.That(afterNotice.LastSequence).IsEqualTo(5UL);
        await Assert.That(afterNotice.JournalEpoch).IsEqualTo("j2");
        await Assert.That(afterNotice.WorkerEpoch).IsEqualTo(2UL);
        await Assert.That(afterNotice.AgentEpoch).IsEqualTo(3UL);
        await Assert.That(afterNotice.UpdatedAtUtc).IsEqualTo(BaseTime.AddSeconds(1));
        await Assert.That(SessionFold.Apply(afterNotice, notice with { Sequence = 4, Message = "old" }).LastDetail).IsEqualTo("hi");

        SessionSnapshot zeroSeq = SessionFold.Apply(afterNotice, MakeNotice(0, "", 1, 1, "n0", "seq0", default));
        await Assert.That(zeroSeq.JournalEpoch).IsEqualTo("j2");
        await Assert.That(zeroSeq.WorkerEpoch).IsEqualTo(2UL);
        await Assert.That(zeroSeq.AgentEpoch).IsEqualTo(3UL);
        await Assert.That(zeroSeq.UpdatedAtUtc).IsEqualTo(BaseTime.AddSeconds(1));
        await Assert.That(zeroSeq.LastDetail).IsEqualTo("seq0");
    }

    [Test]
    public async Task SessionFold_Covers_All_TurnOutcomes_ProcessPhases_And_Quota_Branches()
    {
        SessionSnapshot state = CreateSnapshot();
        state = SessionFold.Apply(state, new SessionStateChangedEvent
        {
            SessionId = TestSessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            EventId = "s1",
            PublishedAtUtc = BaseTime,
            State = SessionState.Starting,
            Detail = "boot",
        });
        state = SessionFold.Apply(state, new AgentProcessEvent
        {
            SessionId = TestSessionId,
            Sequence = 2,
            JournalEpoch = "j1",
            EventId = "p1",
            Phase = "starting",
            VendorSessionId = "v1",
        });
        state = SessionFold.Apply(state, new AgentProcessEvent
        {
            SessionId = TestSessionId,
            Sequence = 3,
            JournalEpoch = "j1",
            EventId = "p2",
            Phase = "failed",
            VendorSessionId = "",
        });
        await Assert.That(state.VendorSessionId).IsEqualTo("v1");
        await Assert.That(state.LastDetail).IsEqualTo("boot");

        state = SessionFold.Apply(state, new SessionStateChangedEvent
        {
            SessionId = TestSessionId,
            Sequence = 4,
            JournalEpoch = "j1",
            EventId = "s2",
            State = SessionState.RunningTurn,
            Detail = null,
        });
        await Assert.That(state.LastDetail).IsEqualTo("boot");

        state = SessionFold.Apply(state, MakeTurn(5, "t1", "active-1", isCompleted: false));
        state = SessionFold.Apply(state, MakeTurn(6, "t2", "other", isCompleted: true, TurnOutcome.Interrupted));
        await Assert.That(state.ActiveTurnId).IsEqualTo("active-1");
        await Assert.That(state.State).IsEqualTo(SessionState.WarmIdle);
    }

    [Test]
    public async Task SessionFold_Covers_QuotaLimit_And_Remaining_TurnOutcomes()
    {
        SessionSnapshot state = CreateSnapshot() with { ActiveTurnId = "active-1", State = SessionState.AsleepIdle };
        DateTimeOffset reset = BaseTime.AddMinutes(30);
        state = SessionFold.Apply(state, MakeTurn(7, "t3", "active-1", true, TurnOutcome.QuotaLimit, reset));
        state = SessionFold.Apply(state, MakeTurn(8, "t4", "t4", true, TurnOutcome.QuotaLimit, null));
        await Assert.That(state.ActiveTurnId).IsNull();
        await Assert.That(state.State).IsEqualTo(SessionState.AsleepIdle);
        await Assert.That(state.WakeAtUtc).IsEqualTo(reset);

        state = SessionFold.Apply(state, MakeTurn(9, "e1", "y1", true, TurnOutcome.Yielded));
        state = SessionFold.Apply(state, MakeTurn(10, "e2", "y2", true, TurnOutcome.Error));
        state = SessionFold.Apply(state, MakeTurn(11, "e3", "y3", true, TurnOutcome.MaxTurns));
        state = SessionFold.Apply(state, MakeTurn(12, "e4", "y4", true, TurnOutcome.ProcessExit));
        await Assert.That(state.State).IsEqualTo(SessionState.AsleepIdle);
        await Assert.That(state.CompletedTurns).IsEqualTo(6);
    }

    private static NoticeEvent MakeNotice(ulong seq, string epoch, ulong workerEpoch, ulong agentEpoch, string id, string msg, DateTimeOffset ts) => new()
    {
        SessionId = TestSessionId,
        Sequence = seq,
        JournalEpoch = epoch,
        WorkerEpoch = workerEpoch,
        AgentEpoch = agentEpoch,
        EventId = id,
        SourceTimestampUtc = ts,
        Level = "info",
        Code = "c",
        Message = msg,
    };

    private static TurnEvent MakeTurn(ulong seq, string id, string turnId, bool isCompleted, TurnOutcome outcome = TurnOutcome.Success, DateTimeOffset? resetAt = null) => new()
    {
        SessionId = TestSessionId,
        Sequence = seq,
        JournalEpoch = "j1",
        EventId = id,
        TurnId = turnId,
        IsCompleted = isCompleted,
        Outcome = outcome,
        QuotaResetAtUtc = resetAt,
    };

    [Test]
    public async Task SessionFold_Covers_Quota_SendKeys_Interactions_Usage_And_Transcript()
    {
        SessionSnapshot state = CreateSnapshot() with { State = SessionState.AsleepIdle };

        // Non-rejected quota event does not change SleepReason; rejected without LimitingWindow uses fallback text
        state = SessionFold.Apply(state, new QuotaObservedEvent
        {
            SessionId = TestSessionId,
            Sequence = 5,
            JournalEpoch = "j1",
            EventId = "q1",
            Provider = AgentProviderId.Claude,
            AccountId = new AccountId("a1"),
            Status = "allowed",
        });
        await Assert.That(state.SleepReason).IsNull();

        state = SessionFold.Apply(state, new QuotaObservedEvent
        {
            SessionId = TestSessionId,
            Sequence = 6,
            JournalEpoch = "j1",
            EventId = "q2",
            Provider = AgentProviderId.Claude,
            AccountId = new AccountId("a1"),
            Status = "REJECTED",
        });
        await Assert.That(state.LastDetail).IsEqualTo("Quota rejected");

        // SendAdmittedEvent ignores empty key and deduplicates existing key
        state = SessionFold.Apply(state, new SendAdmittedEvent
        {
            SessionId = TestSessionId,
            Sequence = 7,
            JournalEpoch = "j1",
            EventId = "sa1",
            SendKey = "",
            Verb = "prompt",
        });
        state = SessionFold.Apply(state, new SendAdmittedEvent
        {
            SessionId = TestSessionId,
            Sequence = 8,
            JournalEpoch = "j1",
            EventId = "sa2",
            SendKey = "k1",
            Verb = "prompt",
        });
        state = SessionFold.Apply(state, new SendAdmittedEvent
        {
            SessionId = TestSessionId,
            Sequence = 9,
            JournalEpoch = "j1",
            EventId = "sa3",
            SendKey = "k1",
            Verb = "prompt",
        });
        await Assert.That(state.AdmittedSendKeys.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SessionFold_Covers_Missing_Interaction_Zero_Usage_And_Unhandled_Transcript()
    {
        SessionSnapshot state = CreateSnapshot() with { State = SessionState.AsleepIdle };

        // Removing non-existent interaction is a no-op
        state = SessionFold.Apply(state, new InteractionResolvedEvent
        {
            SessionId = TestSessionId,
            Sequence = 10,
            JournalEpoch = "j1",
            EventId = "ir1",
            InteractionId = "missing",
            Outcome = "cancelled",
        });
        await Assert.That(state.PendingInteractions.Count).IsEqualTo(0);

        // Usage with null EstimatedCostUsd and zero total tokens computes 0.0 ratio
        state = SessionFold.Apply(state, new UsageObservedEvent
        {
            SessionId = TestSessionId,
            Sequence = 11,
            JournalEpoch = "j1",
            EventId = "u1",
            TurnId = "t",
            Model = "m",
            CacheWrite5mTokens = 3,
            CacheWrite1hTokens = 7,
            EstimatedCostUsd = null,
        });
        await Assert.That(state.TotalCacheWriteTokens).IsEqualTo(10UL);
        await Assert.That(state.TotalSpentUsd).IsEqualTo(0m);
        await Assert.That(state.LastCacheReadRatio).IsEqualTo(0.0);

        // Unhandled durable event updates sequence only
        state = SessionFold.Apply(state, new TranscriptItemEvent
        {
            SessionId = TestSessionId,
            Sequence = 12,
            JournalEpoch = "j1",
            EventId = "tr1",
            ItemId = "i1",
            Kind = "assistant_text",
            IsCompleted = true,
            Text = "hello",
        });
        await Assert.That(state.LastSequence).IsEqualTo(12UL);
    }

    // -------------------------------------------------------------------------
    // ToolPolicyCompiler
    // -------------------------------------------------------------------------

    [Test]
    public async Task ToolPolicyCompiler_Compile_All_Providers_Mcp_Shell_And_Flags()
    {
        ToolPolicyCompiler compiler = new();
        await Assert.That(() => compiler.Compile(AgentProviderId.Claude, null!)).ThrowsExactly<ArgumentNullException>();

        ToolPolicySpec fullAllowed = new()
        {
            Allowed =
            [
                ToolCapability.FileRead, ToolCapability.FileSearch, ToolCapability.FileWrite,
                ToolCapability.ShellExec, ToolCapability.WebFetch, ToolCapability.WebSearch, ToolCapability.McpAccess,
            ],
            Denied = [ToolCapability.WebFetch],
            AllowedShellPrefixes = [" git status ", "   "],
            DeniedShellPatterns = [" rm -rf ", ""],
            ProtectedPaths = [" .env ", ""],
            ReadOnlyWorkspace = true,
        };

        CompiledLaunchToolPolicy claude = compiler.Compile(
            AgentProviderId.Claude,
            fullAllowed,
            extraAllowedShellPrefixes: ["dotnet test", "git status"],
            mcpServerNames: ["zeta", "alpha", "alpha", "  "]);
        await Assert.That(claude.AllowedTools).Contains("Read");
        await Assert.That(claude.AllowedTools).Contains("mcp__alpha__*");
        await Assert.That(claude.AllowedTools).Contains("mcp__zeta__*");
        await Assert.That(claude.DisallowedTools).Contains("Edit");
        await Assert.That(claude.DisallowedTools).Contains("WebFetch");
        await Assert.That(claude.DisableWebSearch).IsFalse();
        await Assert.That(claude.AllowedShellPrefixes.Count).IsEqualTo(2);
        await Assert.That(claude.AllowedShellPrefixes[0]).IsEqualTo("dotnet test");

        // Denied MCP with no server names emits wildcard mcp__* and disables web search
        CompiledLaunchToolPolicy agy = compiler.Compile(
            AgentProviderId.Antigravity,
            new ToolPolicySpec { Allowed = [ToolCapability.FileRead] });
        await Assert.That(agy.AllowedTools).Contains("read_file");
        await Assert.That(agy.DisallowedTools).Contains("mcp__*");
        await Assert.That(agy.DisallowedTools).Contains("run_command");
        await Assert.That(agy.DisableWebSearch).IsTrue();

        CompiledLaunchToolPolicy grok = compiler.Compile(
            AgentProviderId.Grok,
            new ToolPolicySpec { Allowed = [ToolCapability.FileSearch, ToolCapability.ShellExec, ToolCapability.WebFetch, ToolCapability.WebSearch] });
        await Assert.That(grok.AllowedTools).Contains("grep");
        await Assert.That(grok.AllowedTools).Contains("list_dir");
        await Assert.That(grok.AllowedTools).Contains("run_terminal_command");
        await Assert.That(grok.AllowedTools).Contains("web_fetch");
        await Assert.That(grok.AllowedTools).Contains("web_search");
        await Assert.That(grok.DisallowedTools).Contains("search_replace");

        // Unknown provider expands no native tool names but still handles mcp__*
        CompiledLaunchToolPolicy other = compiler.Compile(
            new AgentProviderId("other"),
            new ToolPolicySpec { Allowed = [ToolCapability.FileRead] });
        await Assert.That(other.AllowedTools.Count).IsEqualTo(0);
        await Assert.That(other.DisallowedTools).Contains("mcp__*");
    }

    [Test]
    public async Task ToolPolicyCompiler_MapToCapability_And_MapRawToolName_Branches()
    {
        ToolPolicyCompiler compiler = new();

        await Assert.That(compiler.MapToCapability(CanonicalToolKind.FileRead)).IsEqualTo(ToolCapability.FileRead);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.FileSearch)).IsEqualTo(ToolCapability.FileSearch);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.FileWrite)).IsEqualTo(ToolCapability.FileWrite);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.ShellExec)).IsEqualTo(ToolCapability.ShellExec);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.WebFetch)).IsEqualTo(ToolCapability.WebFetch);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.WebSearch)).IsEqualTo(ToolCapability.WebSearch);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.McpTool)).IsEqualTo(ToolCapability.McpAccess);
        await Assert.That(compiler.MapToCapability(CanonicalToolKind.Unknown)).IsNull();

        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "   ")).IsEqualTo(CanonicalToolKind.Unknown);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "  LS  ")).IsEqualTo(CanonicalToolKind.FileSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "MultiEdit")).IsEqualTo(CanonicalToolKind.FileWrite);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "NotebookEdit")).IsEqualTo(CanonicalToolKind.FileWrite);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "WebFetch")).IsEqualTo(CanonicalToolKind.WebFetch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "WebSearch")).IsEqualTo(CanonicalToolKind.WebSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "MCP__db__query")).IsEqualTo(CanonicalToolKind.McpTool);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Claude, "nope")).IsEqualTo(CanonicalToolKind.Unknown);

        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "view_file")).IsEqualTo(CanonicalToolKind.FileRead);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "list_dir")).IsEqualTo(CanonicalToolKind.FileSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "replace_file_content")).IsEqualTo(CanonicalToolKind.FileWrite);

        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "shell")).IsEqualTo(CanonicalToolKind.ShellExec);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "grep")).IsEqualTo(CanonicalToolKind.FileSearch);

        // Fallback provider checks Claude -> Antigravity -> Grok
        AgentProviderId custom = new("other");
        await Assert.That(compiler.MapRawToolName(custom, "NotebookEdit")).IsEqualTo(CanonicalToolKind.FileWrite);
        await Assert.That(compiler.MapRawToolName(custom, "view_file")).IsEqualTo(CanonicalToolKind.FileRead);
        await Assert.That(compiler.MapRawToolName(custom, "run_terminal_command")).IsEqualTo(CanonicalToolKind.ShellExec);
        await Assert.That(compiler.MapRawToolName(custom, "unrecognized")).IsEqualTo(CanonicalToolKind.Unknown);
    }

    // -------------------------------------------------------------------------
    // SemVerRangeMatcher
    // -------------------------------------------------------------------------

    [Test]
    public async Task SemVerRangeMatcher_Covers_Operators_Caret_Tilde_Wildcard_And_Invalid()
    {
        await Assert.That(SemVerRangeMatcher.IsMatch("", "*")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("not-a-version", ">=1.0.0")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.3", null)).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.3", "   ")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.3", "*")).IsTrue();

        await Assert.That(SemVerRangeMatcher.IsMatch("v1.2.3+build.4", "= 1.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.3", "1.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.4", "1.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.0", ">= 1.5.0 < 2.1.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.1.0", ">= 1.5.0 < 2.1.0")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.5.0", "> 1.5.0")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.5.1", "> 1.5.0 <= 1.5.1")).IsTrue();

        // Caret: major > 0, major == 0 & minor > 0, major == 0 & minor == 0
        await Assert.That(SemVerRangeMatcher.IsMatch("1.9.9", "^1.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.0", "^1.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("0.2.9", "^0.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("0.3.0", "^0.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("0.0.3", "^0.0.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("0.0.4", "^0.0.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0", "^invalid")).IsFalse();

        // Tilde: 1-part vs multi-part
        await Assert.That(SemVerRangeMatcher.IsMatch("1.9.0", "~1")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.0", "~1")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.9", "~1.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.3.0", "~1.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0", "~invalid")).IsFalse();
    }

    [Test]
    public async Task SemVerRangeMatcher_Covers_Prerelease_And_TryParseVersion()
    {
        // Release > prerelease; numeric < alphanumeric; length tiebreaker
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.1", "<1.0.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0", ">1.0.0-rc.1")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-1", "<1.0.0-alpha")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.2", ">1.0.0-alpha.1")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.10", ">1.0.0-alpha.2")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.1", ">1.0.0-alpha")).IsTrue();

        bool ok = SemVerRangeMatcher.TryParseVersion("V2.4.6.1-preview.2+sha", out int maj, out int min, out int pat, out string? pre);
        await Assert.That(ok).IsTrue();
        await Assert.That(maj).IsEqualTo(2);
        await Assert.That(min).IsEqualTo(4);
        await Assert.That(pat).IsEqualTo(6);
        await Assert.That(pre).IsEqualTo("preview.2");

        await Assert.That(SemVerRangeMatcher.TryParseVersion("1.0.0-", out _, out _, out _, out _)).IsFalse();
        await Assert.That(SemVerRangeMatcher.TryParseVersion("1.x.0", out _, out _, out _, out _)).IsFalse();
        await Assert.That(SemVerRangeMatcher.TryParseVersion("1.0.0.bad", out _, out _, out _, out _)).IsFalse();
        await Assert.That(SemVerRangeMatcher.TryParseVersion("   ", out _, out _, out _, out _)).IsFalse();
    }

    // -------------------------------------------------------------------------
    // InMemoryCapabilityRegistry
    // -------------------------------------------------------------------------

    [Test]
    public async Task InMemoryCapabilityRegistry_Register_Overwrite_Get_List_And_Validate()
    {
        AgentPackage agentZ = CreateAgent("zeta", "1.0");
        AgentPackage agentA = CreateAgent("alpha", "1.0");
        SkillPackage skillZ = CreateSkill("z-skill", "1.0");
        SkillPackage skillA = CreateSkill("a-skill", "1.0");
        CanonicalMcpServer mcpHttp = new StreamableHttpMcpServer { Name = "http-srv", Endpoint = new Uri("https://example.invalid/mcp") };
        CanonicalMcpServer mcpSse = new LegacySseMcpServer { Name = "sse-srv", SseEndpoint = new Uri("https://example.invalid/sse") };

        InMemoryCapabilityRegistry registry = new([agentZ, agentA], [skillZ, skillA], [mcpHttp, mcpSse]);

        // Sorted lists (explicit ordinal order assertions)
        IReadOnlyList<AgentPackage> agents = registry.ListAgents();
        IReadOnlyList<SkillPackage> skills = registry.ListSkills();
        IReadOnlyList<CanonicalMcpServer> servers = registry.ListMcpServers();
        await Assert.That(agents.Count).IsEqualTo(2);
        await Assert.That(agents[0].Slug).IsEqualTo("alpha");
        await Assert.That(agents[1].Slug).IsEqualTo("zeta");
        await Assert.That(skills.Count).IsEqualTo(2);
        await Assert.That(skills[0].Name).IsEqualTo("a-skill");
        await Assert.That(skills[1].Name).IsEqualTo("z-skill");
        await Assert.That(servers.Count).IsEqualTo(2);
        await Assert.That(servers[0].Name).IsEqualTo("http-srv");
        await Assert.That(servers[1].Name).IsEqualTo("sse-srv");

        // Missing lookups return null
        await Assert.That(registry.GetAgent("missing")).IsNull();
        await Assert.That(registry.GetSkill("missing")).IsNull();
        await Assert.That(registry.GetMcpServer("missing")).IsNull();

        // Overwrite existing entries
        registry.RegisterAgent(CreateAgent("alpha", "2.0"));
        registry.RegisterSkill(CreateSkill("a-skill", "2.0"));
        registry.RegisterMcpServer(new StdioMcpServer { Name = "http-srv", Command = "node" });
        await Assert.That(registry.GetAgent("alpha")?.Version).IsEqualTo("2.0");
        await Assert.That(registry.GetSkill("a-skill")?.Version).IsEqualTo("2.0");
        await Assert.That(registry.GetMcpServer("http-srv") is StdioMcpServer).IsTrue();

        // Validation errors
        await Assert.That(() => registry.RegisterAgent(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => registry.RegisterAgent(CreateAgent("  ", "1.0"))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => registry.RegisterSkill(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => registry.RegisterSkill(CreateSkill(" ", "1.0"))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => registry.RegisterMcpServer(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => registry.RegisterMcpServer(new StdioMcpServer { Name = "", Command = "x" })).ThrowsExactly<ArgumentException>();
        await Assert.That(() => registry.GetAgent(" ")).ThrowsExactly<ArgumentException>();
        await Assert.That(() => registry.GetSkill("")).ThrowsExactly<ArgumentException>();
        await Assert.That(() => registry.GetMcpServer("  ")).ThrowsExactly<ArgumentException>();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static SessionSnapshot CreateSnapshot() => new()
    {
        SessionId = TestSessionId,
        Provider = AgentProviderId.Claude,
        State = SessionState.AsleepIdle,
        JournalEpoch = "j1",
        UpdatedAtUtc = BaseTime,
    };

    private static AgentPackage CreateAgent(string slug, string version) => new()
    {
        Slug = slug,
        Version = version,
        DisplayName = slug,
        Description = "test agent",
        SystemPrompt = "sys",
        Model = new ModelIntent(ModelTier.BalancedCoding),
        Tools = new ToolPolicySpec(),
    };

    private static SkillPackage CreateSkill(string name, string version) => new()
    {
        Name = name,
        Version = version,
        Description = "test skill",
        BodyMarkdown = "body",
    };

    private static string BuildJsonStringObject(string fieldName, string value)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString(fieldName, value);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string CreateWorkspace()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"agentsdk-gap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteSafe(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
