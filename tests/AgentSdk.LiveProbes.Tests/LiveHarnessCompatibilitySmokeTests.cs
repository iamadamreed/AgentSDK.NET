using System.Diagnostics;
using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Mcp;
using AgentSdk.Session;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.LiveProbes.Tests;

/// <summary>
/// Guardrail unit tests and opt-in live C# compatibility smoke tests across Claude,
/// Antigravity, and Grok using approved lowest-quota models at <see cref="ReasoningEffort.Low"/>.
/// Set <c>AGENTSDK_RUN_LIVE_HARNESS_SMOKE=1</c> to execute the live provider smoke tests.
/// </summary>
public sealed class LiveHarnessCompatibilitySmokeTests
{
    private const string OptInEnvVar = "AGENTSDK_RUN_LIVE_HARNESS_SMOKE";
    private const string ProbeFileName = "probe.txt";
    private const string ProbeFileContents = "PROBE_FILE_OK_42";
    private const string SmokeAgentSlug = "live-smoke-agent";
    private static readonly TimeSpan PerTurnTimeout = TimeSpan.FromSeconds(45);

    [Test]
    [Arguments("claude", "haiku")]
    [Arguments("claude", "claude-haiku-5-5")]
    [Arguments("claude", "claude-haiku-4-5")]
    [Arguments("antigravity", "gemini-helium")]
    [Arguments("antigravity", "gemini-4-hydrogen")]
    [Arguments("grok", "grok-4.5")]
    public async Task Guardrail_Accepts_Approved_Cheapest_Models_At_Low_Effort(
        string providerName,
        string model)
    {
        AgentProviderId provider = new(providerName);
        CheapestModelGuardrail.ValidateOrThrow(provider, model, ReasoningEffort.Low);
        string defaultModel = CheapestModelGuardrail.GetDefaultModel(provider);
        CheapestModelGuardrail.ValidateOrThrow(provider, defaultModel, ReasoningEffort.Low);

        await Assert.That(defaultModel).IsNotNull().And.IsNotEmpty();
    }

    [Test]
    [Arguments("claude", "opus")]
    [Arguments("claude", "sonnet")]
    [Arguments("antigravity", "gemini-4-neon")]
    [Arguments("antigravity", "gemini-4-carbon")]
    [Arguments("grok", "grok-4.7")]
    [Arguments("grok", "grok-4.7-build-fast")]
    [Arguments("grok", "grok-4.6")]
    [Arguments("claude", null)]
    [Arguments("antigravity", "")]
    [Arguments("grok", "   ")]
    public async Task Guardrail_Rejects_Disapproved_Or_Missing_Models(
        string providerName,
        string? model)
    {
        AgentProviderId provider = new(providerName);

        await Assert.That(() =>
                CheapestModelGuardrail.ValidateOrThrow(provider, model, ReasoningEffort.Low))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(ReasoningEffort.Medium)]
    [Arguments(ReasoningEffort.High)]
    [Arguments(ReasoningEffort.ExtraHigh)]
    public async Task Guardrail_Rejects_Non_Low_Reasoning_Effort(ReasoningEffort effort)
    {
        await AssertAllProvidersRejectEffortAsync(effort).ConfigureAwait(false);
    }

    [Test]
    public async Task Guardrail_Rejects_Null_Reasoning_Effort()
    {
        await AssertAllProvidersRejectEffortAsync(effort: null).ConfigureAwait(false);
    }

    private static async Task AssertAllProvidersRejectEffortAsync(ReasoningEffort? effort)
    {
        AgentProviderId[] providers =
        [
            AgentProviderId.Claude,
            AgentProviderId.Antigravity,
            AgentProviderId.Grok,
        ];

        foreach (AgentProviderId provider in providers)
        {
            string model = CheapestModelGuardrail.GetDefaultModel(provider);
            await Assert.That(() => CheapestModelGuardrail.ValidateOrThrow(provider, model, effort))
                .Throws<InvalidOperationException>();
        }
    }

    [Test]
    [NotInParallel("LocalProcessHost")]
    [Arguments("claude")]
    [Arguments("antigravity")]
    [Arguments("grok")]
    public async Task Live_Harness_Compatibility_Smoke_Passes_When_Opted_In(string providerName)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(OptInEnvVar), "1", StringComparison.Ordinal))
        {
            Skip.Test($"Set {OptInEnvVar}=1 to run live harness compatibility smoke test for '{providerName}'.");
            return;
        }

        ProviderSmokeTarget target = ResolveTarget(providerName);
        if (!File.Exists(target.HostAuthPath))
        {
            Skip.Test($"Host auth file for provider '{target.Provider}' is missing; skipping live smoke test.");
            return;
        }

        string model = CheapestModelGuardrail.GetDefaultModel(target.Provider);
        CheapestModelGuardrail.ValidateOrThrow(target.Provider, model, ReasoningEffort.Low);

        string scratchRoot = CreateScratchRoot();
        try
        {
            await RunSmokeScenarioAsync(target, model, scratchRoot).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(scratchRoot);
        }
    }

    private static async Task RunSmokeScenarioAsync(
        ProviderSmokeTarget target,
        string model,
        string scratchRoot)
    {
        string repoDir = Path.Combine(scratchRoot, "repo");
        string stateDir = Path.Combine(scratchRoot, "state");
        SessionId sessionId = new(string.Concat("smoke-", target.Provider.Value, "-", Guid.NewGuid().ToString("N")));

        await InitializeScratchGitRepoAsync(repoDir).ConfigureAwait(false);
        StageIsolatedAuthFile(target, stateDir, sessionId);

        InMemoryCapabilityRegistry registry = CreateSmokeRegistry(target.Provider, model);

        WorkerMcpServer mcpServer = new();
        await using (mcpServer.ConfigureAwait(false))
        {
            using CancellationTokenSource startCts = new(TimeSpan.FromSeconds(15));
            await mcpServer.StartAsync(startCts.Token).ConfigureAwait(false);

            DirectAgentClient client = new(new DirectAgentClientOptions
            {
                CapabilityRegistry = registry,
                McpServer = mcpServer,
                Drivers = [target.Driver],
                SessionStateRootDirectory = stateDir,
                DefaultIdleSleepTimeout = TimeSpan.FromMinutes(2),
            });

            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(
                    new AgentSessionOptions
                    {
                        SessionId = sessionId,
                        Agent = SmokeAgentSlug,
                        ProviderOverride = target.Provider,
                        ModelOverride = model,
                        EffortOverride = ReasoningEffort.Low,
                        WorkingDirectory = repoDir,
                    },
                    startCts.Token).ConfigureAwait(false);

                await using (session.ConfigureAwait(false))
                {
                    await VerifyTurnOnePongAsync(target.Provider, session).ConfigureAwait(false);
                    await VerifyTurnTwoReadProbeFileAsync(session).ConfigureAwait(false);
                    await VerifySleepAndForkLifecycleAsync(session, repoDir).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task VerifyTurnOnePongAsync(
        AgentProviderId provider,
        IAgentSession session)
    {
        TurnObservation observation = await ExecuteStreamedTurnAsync(
            session,
            "Reply with the single word PONG.").ConfigureAwait(false);

        if (provider == AgentProviderId.Claude && IsClaudeAuthExpired(observation))
        {
            Skip.Test("Claude host OAuth token expired; run 'claude /login' to refresh.");
            return;
        }

        await Assert.That(observation.Outcome).IsEqualTo(TurnOutcome.Success);
        await Assert.That(observation.SawContentDelta || !string.IsNullOrWhiteSpace(observation.ResponseText)).IsTrue();
        await Assert.That(observation.ResponseText.Contains("PONG", StringComparison.OrdinalIgnoreCase)).IsTrue();

        bool hasUsage = observation.SawUsageEvent
            || session.CurrentSnapshot.TotalInputTokens > 0
            || session.CurrentSnapshot.TotalOutputTokens > 0;
        await Assert.That(hasUsage).IsTrue();
    }

    private static async Task VerifyTurnTwoReadProbeFileAsync(IAgentSession session)
    {
        TurnObservation observation = await ExecuteStreamedTurnAsync(
            session,
            $"Read {ProbeFileName} and reply with its exact contents.").ConfigureAwait(false);

        await Assert.That(observation.Outcome).IsEqualTo(TurnOutcome.Success);
        await Assert.That(observation.ResponseText.Contains(ProbeFileContents, StringComparison.Ordinal)).IsTrue();
    }

    private static async Task VerifySleepAndForkLifecycleAsync(
        IAgentSession session,
        string repoDir)
    {
        using CancellationTokenSource lifecycleCts = new(TimeSpan.FromSeconds(20));

        await session.SleepAsync(lifecycleCts.Token).ConfigureAwait(false);
        await Assert.That(session.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);

        if (session.Capabilities.SupportsFork)
        {
            IAgentSession forked = await session
                .ForkAsync(new SessionForkOptions { BranchName = "smoke-fork" }, lifecycleCts.Token)
                .ConfigureAwait(false);

            await using (forked.ConfigureAwait(false))
            {
                await Assert.That(forked.CurrentSnapshot.ParentSessionId).IsEqualTo(session.Id);
                await Assert.That(forked.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
                await Assert.That(forked.CurrentSnapshot.Depth).IsEqualTo(session.CurrentSnapshot.Depth + 1);
                await Assert.That(session.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);

                TurnObservation forkTurn = await ExecuteStreamedTurnAsync(
                    forked,
                    "Reply with the single word FORK_OK.")
                    .ConfigureAwait(false);
                await Assert.That(forkTurn.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(forkTurn.ResponseText.Contains("FORK_OK", StringComparison.OrdinalIgnoreCase)).IsTrue();
            }
        }

        using CancellationTokenSource gitCts = new(TimeSpan.FromSeconds(15));
        string gitStatus = await RunGitAsync(repoDir, ["status", "--porcelain"], gitCts.Token)
            .ConfigureAwait(false);
        await Assert.That(gitStatus.Trim()).IsEmpty();
    }

    private static async Task<TurnObservation> ExecuteStreamedTurnAsync(
        IAgentSession session,
        string prompt)
    {
        using CancellationTokenSource turnCts = new(PerTurnTimeout);
        StringBuilder response = new();
        StringBuilder diagnostics = new();
        bool sawContentDelta = false;
        bool sawUsageEvent = false;
        TurnOutcome outcome = TurnOutcome.Unspecified;

        try
        {
            await foreach (AgentEvent evt in session
                .StreamTurnAsync(prompt, options: null, turnCts.Token)
                .ConfigureAwait(false))
            {
                RecordEvent(evt, response, diagnostics, ref sawContentDelta, ref sawUsageEvent, ref outcome);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnostics.AppendLine(ex.Message);
            outcome = TurnOutcome.Error;
        }

        return new TurnObservation(
            outcome,
            response.ToString(),
            diagnostics.ToString(),
            sawContentDelta,
            sawUsageEvent);
    }

    private static void RecordEvent(
        AgentEvent evt,
        StringBuilder response,
        StringBuilder diagnostics,
        ref bool sawContentDelta,
        ref bool sawUsageEvent,
        ref TurnOutcome outcome)
    {
        switch (evt)
        {
            case ContentDeltaEvent delta:
                sawContentDelta = true;
                response.Append(delta.DeltaText);
                break;

            case TranscriptItemEvent item when
                string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal)
                && item.IsCompleted
                && !string.IsNullOrEmpty(item.Text):
                if (response.Length == 0)
                {
                    response.Append(item.Text);
                }

                break;

            case UsageObservedEvent:
                sawUsageEvent = true;
                break;

            case NoticeEvent notice:
                diagnostics.AppendLine(notice.Message);
                break;

            case TurnEvent turn when turn.IsCompleted:
                outcome = turn.Outcome;
                if (!string.IsNullOrEmpty(turn.StopReason))
                {
                    diagnostics.AppendLine(turn.StopReason);
                }

                break;
        }
    }

    private static bool IsClaudeAuthExpired(TurnObservation observation)
    {
        if (observation.Outcome == TurnOutcome.Success)
        {
            return false;
        }

        string combined = string.Concat(observation.DiagnosticsText, "\n", observation.ResponseText);
        return combined.Contains("oauth", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("expired", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("invalid authentication", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("401", StringComparison.Ordinal);
    }

    private static InMemoryCapabilityRegistry CreateSmokeRegistry(
        AgentProviderId provider,
        string model)
    {
        AgentPackage package = new()
        {
            Slug = SmokeAgentSlug,
            Version = "1.0.0",
            DisplayName = "Live Smoke Agent",
            Description = "Minimal lowest-quota agent for live harness compatibility smoke tests.",
            SystemPrompt = "Be concise and follow instructions exactly.",
            Model = new ModelIntent(
                ModelTier.FastScout,
                PreferredProvider: provider,
                ProviderModelOverrides: new Dictionary<AgentProviderId, string>
                {
                    [provider] = model,
                },
                Effort: ReasoningEffort.Low),
            Tools = new ToolPolicySpec
            {
                Allowed =
                [
                    ToolCapability.FileRead,
                    ToolCapability.FileSearch,
                    ToolCapability.McpAccess,
                ],
                Denied =
                [
                    ToolCapability.WebFetch,
                    ToolCapability.WebSearch,
                ],
                ReadOnlyWorkspace = true,
            },
        };

        return new InMemoryCapabilityRegistry(agents: [package]);
    }

    private static ProviderSmokeTarget ResolveTarget(string providerName)
    {
        string homeDir = GetUserHomeDirectory();

        if (string.Equals(providerName, AgentProviderId.Claude.Value, StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderSmokeTarget(
                AgentProviderId.Claude,
                new ClaudeHarnessDriver(),
                Path.Combine(homeDir, ".claude", ".credentials.json"),
                Path.Combine("claude", ".credentials.json"));
        }

        if (string.Equals(providerName, AgentProviderId.Antigravity.Value, StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderSmokeTarget(
                AgentProviderId.Antigravity,
                new AntigravityHarnessDriver(),
                Path.Combine(homeDir, ".gemini", "antigravity-cli", "antigravity-oauth-token"),
                Path.Combine("home", ".gemini", "antigravity-cli", "antigravity-oauth-token"));
        }

        if (string.Equals(providerName, AgentProviderId.Grok.Value, StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderSmokeTarget(
                AgentProviderId.Grok,
                new GrokHarnessDriver(),
                Path.Combine(homeDir, ".grok", "auth.json"),
                Path.Combine("grok-home", "auth.json"));
        }

        throw new InvalidOperationException($"Unsupported live smoke test provider '{providerName}'.");
    }

    private static string GetUserHomeDirectory()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return profile;
        }

        string? envHome = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            return envHome;
        }

        throw new InvalidOperationException("Unable to determine user home directory for host auth lookup.");
    }

    private static void StageIsolatedAuthFile(
        ProviderSmokeTarget target,
        string stateDir,
        SessionId sessionId)
    {
        string destinationPath = Path.Combine(
            stateDir,
            sessionId.Value,
            "config",
            target.IsolatedRelativeAuthPath);

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        // Copy credential file bytes without reading, parsing, or logging contents.
        File.Copy(target.HostAuthPath, destinationPath, overwrite: true);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                destinationPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task InitializeScratchGitRepoAsync(string repoDir)
    {
        Directory.CreateDirectory(repoDir);
        await File.WriteAllTextAsync(Path.Combine(repoDir, ProbeFileName), ProbeFileContents)
            .ConfigureAwait(false);

        using CancellationTokenSource gitCts = new(TimeSpan.FromSeconds(15));
        await RunGitAsync(repoDir, ["init"], gitCts.Token).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["config", "user.email", "smoke@example.invalid"], gitCts.Token).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["config", "user.name", "AgentSdk Smoke"], gitCts.Token).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["add", ProbeFileName], gitCts.Token).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["commit", "-m", "Add probe file"], gitCts.Token).ConfigureAwait(false);
    }

    private static async Task<string> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        ProcessStartInfo psi = new("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process.");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed with exit code {process.ExitCode}: {stderr.Trim()}");
        }

        return stdout;
    }

    private static string CreateScratchRoot()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            string.Concat("agentsdk-live-smoke-", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort scratch cleanup.
        }
    }

    private sealed record ProviderSmokeTarget(
        AgentProviderId Provider,
        IHarnessDriver Driver,
        string HostAuthPath,
        string IsolatedRelativeAuthPath);

    private sealed record TurnObservation(
        TurnOutcome Outcome,
        string ResponseText,
        string DiagnosticsText,
        bool SawContentDelta,
        bool SawUsageEvent);
}
