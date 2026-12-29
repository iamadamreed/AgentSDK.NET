using System.Globalization;
using System.Threading.Channels;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Session.Runtime;

/// <summary>
/// Supervises child harness process launch, reattach, admission slots, crash-loop circuit leases,
/// account pool leases, OAuth auth-file refresh commits, inbound line pumping, and exit watching.
/// </summary>
internal sealed class SessionProcessSupervisor(
    SessionRuntimeOptions options,
    SessionId sessionId,
    AgentProviderId provider,
    TimeProvider timeProvider,
    IRuntimePermissionCallback permissionCallback,
    Func<ulong, TimestampedLine, CancellationToken, ValueTask> onInboundLine,
    Func<ulong, ProcessExitInfo, CancellationToken, ValueTask> onProcessExited,
    Action cancelPendingPermissionEvaluations,
    ulong initialLastProcessedSourceLine,
    AccountId? initialAccountId)
{
    private static readonly TimeSpan FastCrashThreshold = TimeSpan.FromSeconds(2);

    private readonly string _providerCircuitKey = $"provider:{provider.Value}";
    private readonly string _sessionCircuitKey = $"session:{sessionId.Value}";

    private IProcessHandle? _processHandle;
    private IHarnessConnection? _connection;
    private CancellationTokenSource? _processPumpCts;
    private Task? _linePumpTask;
    private Task? _exitWatchTask;
    private CircuitLease? _sessionCircuitLease;
    private CircuitLease? _providerCircuitLease;
    private AccountId? _activeAccountId = initialAccountId;
    private AccountLease? _activeAccountLease;
    private AccountAuthMaterial? _launchedAccountAuth;
    private string? _launchedConfigDirectory;
    private bool _allowAccountSwitchForNextLaunch;
    private int _admissionSlotHeld;
    private DateTimeOffset? _processStartedAtUtc;
    private bool _handshakeCompleted;
    private bool _recycleProcessAfterTurn;
    private ulong _lastProcessedSourceLine = initialLastProcessedSourceLine;

    public IProcessHandle? ProcessHandle => _processHandle;

    public IHarnessConnection? Connection => _connection;

    public bool HasActiveProcess => _processHandle is not null && _connection is not null;

    public AccountId? ActiveAccountId
    {
        get => _activeAccountId;
        set => _activeAccountId = value;
    }

    public bool AllowAccountSwitchForNextLaunch
    {
        get => _allowAccountSwitchForNextLaunch;
        set => _allowAccountSwitchForNextLaunch = value;
    }

    public bool RecycleProcessAfterTurn
    {
        get => _recycleProcessAfterTurn;
        set => _recycleProcessAfterTurn = value;
    }

    public bool IsFastCrash()
    {
        TimeSpan uptime = _processStartedAtUtc.HasValue
            ? timeProvider.GetUtcNow() - _processStartedAtUtc.Value
            : TimeSpan.Zero;
        return !_handshakeCompleted || uptime < FastCrashThreshold;
    }

    public async Task AcquireAdmissionSlotAsync(CancellationToken ct)
    {
        if (options.AdmissionController is not { } admission)
        {
            return;
        }

        AdmissionDecision decision = await admission
            .TryAdmitProcessAsync(options.WorkingDirectory, options.TempDirectory, ct)
            .ConfigureAwait(false);
        if (!decision.Admitted)
        {
            string reason = decision.RejectionReason ?? "Host overloaded.";
            throw new HostAdmissionRejectedException(reason, decision.RetryAfter, $"Process launch rejected: {reason}");
        }

        Volatile.Write(ref _admissionSlotHeld, 1);
    }

    public void ReleaseAdmissionSlot()
    {
        if (Interlocked.Exchange(ref _admissionSlotHeld, 0) != 0)
        {
            options.AdmissionController?.ReleaseProcessSlot();
        }
    }

    public void AcquireCircuitLeases()
    {
        if (options.CrashLoopBreaker is not { } breaker)
        {
            return;
        }

        if (!breaker.TryAcquireAttempt(_providerCircuitKey, out CircuitLease? providerLease, out DateTimeOffset? providerRetry))
        {
            throw new ProcessCircuitOpenException(
                _providerCircuitKey,
                providerRetry,
                $"Crash-loop circuit breaker is open for provider '{provider.Value}'.");
        }

        if (!breaker.TryAcquireAttempt(_sessionCircuitKey, out CircuitLease? sessionLease, out DateTimeOffset? sessionRetry))
        {
            if (providerLease is not null)
            {
                breaker.RecordOutcome(providerLease, succeeded: false, isFastCrash: false, countsAsFailure: false);
            }

            throw new ProcessCircuitOpenException(
                _sessionCircuitKey,
                sessionRetry,
                $"Crash-loop circuit breaker is open for session '{sessionId.Value}'.");
        }

        _providerCircuitLease = providerLease;
        _sessionCircuitLease = sessionLease;
    }

    public void RecordCircuitOutcome(bool succeeded, bool isFastCrash, bool countsAsFailure)
    {
        CircuitLease? sessionLease = Interlocked.Exchange(ref _sessionCircuitLease, null);
        CircuitLease? providerLease = Interlocked.Exchange(ref _providerCircuitLease, null);
        if (options.CrashLoopBreaker is not { } breaker)
        {
            return;
        }

        if (sessionLease is not null)
        {
            breaker.RecordOutcome(sessionLease, succeeded, isFastCrash, countsAsFailure);
        }

        if (providerLease is not null)
        {
            breaker.RecordOutcome(providerLease, succeeded, isFastCrash, countsAsFailure);
        }
    }

    public async Task<AccountAuthMaterial?> AcquireAccountAndAuthAsync(
        SessionSnapshot snap,
        StartMode mode,
        IReadOnlySet<AccountId>? excludedAccounts,
        CancellationToken ct)
    {
        if (options.AccountPool is { } pool)
        {
            AccountId? preferred = _activeAccountId ?? options.AccountId ?? snap.AccountId;
            AccountLease lease = AcquirePoolLease(pool, preferred, mode, excludedAccounts);
            _activeAccountLease = lease;
            _activeAccountId = lease.AccountId;
        }
        else
        {
            _activeAccountId = options.AccountId ?? snap.AccountId;
        }

        if (options.AccountCredentialStore is { } store && _activeAccountId is { } accountId)
        {
            return await store.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);
        }

        return null;
    }

    public void RecordLaunchAuthState(HarnessStartSpec spec, AccountAuthMaterial? accountAuth)
    {
        _allowAccountSwitchForNextLaunch = false;
        _launchedAccountAuth = accountAuth;
        _launchedConfigDirectory = spec.ConfigDirectory;
    }

    public void ConfirmAccountLeaseStarted()
    {
        if (_activeAccountLease is { } lease)
        {
            options.AccountPool?.ConfirmLaunchStarted(lease);
        }
    }

    public void ReleaseAccountLease()
    {
        AccountLease? lease = Interlocked.Exchange(ref _activeAccountLease, null);
        if (lease is not null)
        {
            options.AccountPool?.Release(lease);
        }
    }

    public HarnessStartSpec BuildHarnessStartSpec(
        SessionSnapshot snap,
        StartMode mode,
        string vendorSessionId,
        string? sourceVendorSessionId,
        ulong epoch,
        AccountAuthMaterial? accountAuth) => new()
        {
            SessionId = sessionId,
            VendorSessionId = vendorSessionId,
            SourceVendorSessionId = mode == StartMode.Fork ? sourceVendorSessionId : null,
            Mode = mode,
            AgentEpoch = epoch,
            WorkingDirectory = options.WorkingDirectory,
            ConfigDirectory = options.ConfigDirectory,
            TempDirectory = options.TempDirectory,
            Model = options.Model,
            Effort = options.Effort,
            SystemPromptSnapshot = options.SystemPromptSnapshot,
            Bundle = options.Bundle,
            DisableBackgroundTasks = options.DisableBackgroundTasks,
            AllowedTools = options.AllowedTools,
            DisallowedTools = options.DisallowedTools,
            McpServers = options.McpServers,
            OutputJsonSchema = options.OutputJsonSchema,
            AccountId = _activeAccountId ?? options.AccountId ?? snap.AccountId,
            AccountAuth = accountAuth,
            AllowAccountSwitchOnResume = _allowAccountSwitchForNextLaunch,
            FallbackModel = options.FallbackModel,
            MaxStepsPerTurn = options.MaxStepsPerTurn,
            MaxBudgetUsd = ComputeMaxBudgetUsd(options, snap),
            DisableBuiltInTools = options.DisableBuiltInTools,
            AllowedBuiltInTools = options.AllowedBuiltInTools,
            AdditionalPathDirectories = options.AdditionalPathDirectories,
            ExtraEnvironment = options.ExtraEnvironment,
            ProviderOptionsJson = options.ProviderOptionsJson,
        };

    internal static decimal? ComputeMaxBudgetUsd(SessionRuntimeOptions options, SessionSnapshot snap)
    {
        decimal? lifetimeRemaining = null;
        if (options.MaxCostUsd is { } maxCost)
        {
            decimal remaining = maxCost - snap.TotalSpentUsd;
            if (remaining <= 0m)
            {
                throw new BudgetExceededException(snap.TotalSpentUsd, maxCost);
            }

            lifetimeRemaining = remaining;
        }

        return (options.MaxCostPerTurnUsd, lifetimeRemaining) switch
        {
            ({ } perTurn, { } remaining) => Math.Min(perTurn, remaining),
            ({ } perTurn, null) => perTurn,
            (null, { } remaining) => remaining,
            _ => null,
        };
    }

    public async Task<(IProcessHandle Handle, IHarnessConnection Connection)> LaunchAndOpenAsync(
        HarnessStartSpec spec,
        AgentLaunchPlan plan,
        ulong epoch,
        Action<string> onWatchdogKill,
        CancellationToken ct)
    {
        (CancellationTokenSource? timeoutCts, CancellationTokenSource? linkedCts, CancellationToken handshakeCt) =
            CreateTimeoutToken(options.HandshakeTimeout, ct);
        IProcessHandle? handle = null;
        try
        {
            handle = await options.ProcessHost.LaunchAsync(
                new ProcessLaunchRequest(sessionId, epoch, plan),
                handshakeCt).ConfigureAwait(false);
            IProcessHandle launchedHandle = handle;
            handle = null; // Ownership transferred to OpenHarnessConnectionOrDisposeAsync.
            IHarnessConnection connection = await OpenHarnessConnectionOrDisposeAsync(spec, launchedHandle, plan.ExecutablePath, handshakeCt)
                .ConfigureAwait(false);
            _connection = connection;
            _processStartedAtUtc = timeProvider.GetUtcNow();
            _handshakeCompleted = true;
            _recycleProcessAfterTurn = false;
            Volatile.Write(ref _lastProcessedSourceLine, 0);
            return (launchedHandle, connection);
        }
        catch (OperationCanceledException ex) when (timeoutCts is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
        {
            onWatchdogKill("handshake_timeout");
            RecordCircuitOutcome(succeeded: false, isFastCrash: true, countsAsFailure: true);
            ReleaseAccountLease();
            ReleaseAdmissionSlot();
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            throw new TimeoutException($"Harness handshake timed out after {options.HandshakeTimeout}.", ex);
        }
        catch (Exception ex)
        {
            bool callerCanceled = ex is OperationCanceledException && ct.IsCancellationRequested;
            RecordCircuitOutcome(succeeded: false, isFastCrash: true, countsAsFailure: !callerCanceled);
            ReleaseAccountLease();
            ReleaseAdmissionSlot();
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    public async Task<(IProcessHandle Handle, IHarnessConnection Connection, ulong AfterLine)?> TryReattachAsync(
        SessionSnapshot snap,
        ProcessIdentity activeProc,
        string? sourceVendorSessionId,
        Func<Task> onCleanupFailedAttach,
        CancellationToken ct)
    {
        IProcessHandle? handle = await ProbeReattachHandleAsync(snap.AgentEpoch, activeProc, ct)
            .ConfigureAwait(false);
        AgentSdkDiagnostics.ProcessReattaches.Add(
            1,
            new KeyValuePair<string, object?>(
                AgentSdkDiagnostics.ReattachOutcomeTag,
                handle is not null ? "succeeded" : "missed"));

        if (handle is null)
        {
            return null;
        }

        try
        {
            ulong afterLine = Volatile.Read(ref _lastProcessedSourceLine);
            IHarnessConnection connection = await OpenReattachedConnectionAsync(
                snap,
                handle,
                sourceVendorSessionId,
                ct).ConfigureAwait(false);
            IProcessHandle ownedHandle = handle;
            handle = null;
            return (ownedHandle, connection, afterLine);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception)
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
            else if (_processHandle is not null || _connection is not null)
            {
                await onCleanupFailedAttach().ConfigureAwait(false);
            }

            return null;
        }
    }

    private async Task<IHarnessConnection> OpenReattachedConnectionAsync(
        SessionSnapshot snap,
        IProcessHandle handle,
        string? sourceVendorSessionId,
        CancellationToken ct)
    {
        StartMode mode = string.IsNullOrEmpty(snap.VendorSessionId) ? StartMode.New : StartMode.Resume;
        string vendorSessionId = snap.VendorSessionId ?? Guid.NewGuid().ToString("D");
        HarnessStartSpec spec = BuildHarnessStartSpec(snap, mode, vendorSessionId, sourceVendorSessionId, snap.AgentEpoch, accountAuth: null) with
        {
            IsReattach = true,
        };

        IHarnessConnection connection = await options.Driver.OpenConnectionAsync(
            spec,
            handle,
            permissionCallback,
            ct).ConfigureAwait(false);

        _processHandle = handle;
        _connection = connection;
        _processStartedAtUtc = timeProvider.GetUtcNow();
        _handshakeCompleted = true;
        _recycleProcessAfterTurn = false;
        return connection;
    }

    public void StartProcessPumps(IProcessHandle handle, ulong epoch, ulong afterLine)
    {
        CancellationTokenSource pumpCts = new();
        _processPumpCts = pumpCts;
        _linePumpTask = BackgroundTaskRunner.RunDetached(() => PumpLinesAsync(handle, epoch, afterLine, pumpCts.Token));
        _exitWatchTask = BackgroundTaskRunner.RunDetached(() => WatchExitAsync(handle, epoch, pumpCts.Token));
    }

    public async Task<(IHarnessConnection? Connection, int? ExitedProcessId)> DetachAndCloseAsync()
    {
        IHarnessConnection? conn = _connection;
        IProcessHandle? handle = _processHandle;
        CancellationTokenSource? pumpCts = _processPumpCts;
        Task? linePump = _linePumpTask;
        Task? exitWatch = _exitWatchTask;

        _connection = null;
        _processHandle = null;
        _processPumpCts = null;
        _linePumpTask = null;
        _exitWatchTask = null;
        _processStartedAtUtc = null;
        _handshakeCompleted = false;
        _recycleProcessAfterTurn = false;
        cancelPendingPermissionEvaluations();

        if (pumpCts is not null)
        {
            await pumpCts.CancelAsync().ConfigureAwait(false);
        }

        if (conn is not null)
        {
            try
            {
                await conn.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (handle is not null)
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }

        await AwaitQuietlyAsync(linePump).ConfigureAwait(false);
        await AwaitQuietlyAsync(exitWatch).ConfigureAwait(false);

        pumpCts?.Dispose();
        await CommitRefreshedAuthFileIfChangedAsync().ConfigureAwait(false);
        RecordCircuitOutcome(succeeded: true, isFastCrash: false, countsAsFailure: false);
        ReleaseAccountLease();
        ReleaseAdmissionSlot();

        return (conn, handle?.ProcessId);
    }

    public static ProcessIdentity GetHandleIdentity(IProcessHandle handle) =>
        handle is ISupervisedProcessHandle supervised
            ? supervised.Identity
            : new ProcessIdentity(handle.ProcessId, 0);

    private AccountLease AcquirePoolLease(
        IAccountPool pool,
        AccountId? preferred,
        StartMode mode,
        IReadOnlySet<AccountId>? excluded)
    {
        if (pool.TryAcquire(provider, preferred, excluded, out AccountLease? lease, out DateTimeOffset? retryAt)
            && lease is not null)
        {
            return lease;
        }

        if (mode == StartMode.Resume && options.AllowAccountSwitchOnResume && preferred is { } stickyAccount)
        {
            HashSet<AccountId> excludedWithSticky = excluded is not null ? new HashSet<AccountId>(excluded) : [];
            excludedWithSticky.Add(stickyAccount);
            if (pool.TryAcquire(provider, preferredAccountId: null, excludedWithSticky, out lease, out retryAt)
                && lease is not null)
            {
                _allowAccountSwitchForNextLaunch = true;
                AgentSdkDiagnostics.AccountFailovers.Add(
                    1,
                    new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, provider.Value),
                    new KeyValuePair<string, object?>(AgentSdkDiagnostics.AccountFailoverReasonTag, "resume_cooldown"));
                return lease;
            }
        }

        throw new QuotaExceededException(
            provider,
            preferred ?? new AccountId("pool"),
            limitingWindow: null,
            retryAt,
            $"No eligible account available for provider '{provider.Value}'.");
    }

    private static readonly TimeSpan StartupExitHarvestTimeout = TimeSpan.FromMilliseconds(250);

    private async Task<IHarnessConnection> OpenHarnessConnectionOrDisposeAsync(
        HarnessStartSpec spec,
        IProcessHandle handle,
        string executablePath,
        CancellationToken ct)
    {
        try
        {
            IHarnessConnection connection = await options.Driver.OpenConnectionAsync(
                spec,
                handle,
                permissionCallback,
                ct).ConfigureAwait(false);
            _processHandle = handle;
            return connection;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or ChannelClosedException)
        {
            ProcessExitInfo? exitInfo = await TryHarvestEarlyExitAsync(handle).ConfigureAwait(false);
            await handle.DisposeAsync().ConfigureAwait(false);
            throw new AgentStartupException(FormatHandshakeStartupError(executablePath, exitInfo, ex), ex);
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<ProcessExitInfo?> TryHarvestEarlyExitAsync(IProcessHandle handle)
    {
        using CancellationTokenSource harvestCts = new(StartupExitHarvestTimeout);
        try
        {
            return await handle.WaitForExitAsync(harvestCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or ChannelClosedException or IOException)
        {
            return null;
        }
    }

    private static string FormatHandshakeStartupError(string executablePath, ProcessExitInfo? exitInfo, Exception cause)
    {
        if (exitInfo is null)
        {
            return $"Harness process '{executablePath}' failed during startup handshake: {cause.Message}";
        }

        string exitCode = exitInfo.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        string redactedStderr = string.IsNullOrWhiteSpace(exitInfo.StderrTail)
            ? string.Empty
            : SecretRedactor.Redact(exitInfo.StderrTail);
        return string.IsNullOrEmpty(redactedStderr)
            ? $"Harness process '{executablePath}' failed during startup handshake (exit code {exitCode}, reason {exitInfo.Reason})."
            : $"Harness process '{executablePath}' failed during startup handshake (exit code {exitCode}, reason {exitInfo.Reason}). Stderr: {redactedStderr}";
    }

    private async Task<IProcessHandle?> ProbeReattachHandleAsync(
        ulong agentEpoch,
        ProcessIdentity activeProc,
        CancellationToken ct)
    {
        try
        {
            ulong afterLine = Volatile.Read(ref _lastProcessedSourceLine);
            if (options.ProcessHost is IReattachableProcessHost reattachable)
            {
                return await reattachable.TryReattachAsync(
                    new ProcessReattachRequest(sessionId, agentEpoch, afterLine, activeProc),
                    ct).ConfigureAwait(false);
            }

            return await options.ProcessHost.TryReattachAsync(sessionId, agentEpoch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task PumpLinesAsync(IProcessHandle handle, ulong epoch, ulong afterLine, CancellationToken ct)
    {
        try
        {
            await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine, ct).ConfigureAwait(false))
            {
                await onInboundLine(epoch, line, ct).ConfigureAwait(false);
                AdvanceLastProcessedSourceLine(line.LineNumber);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private void AdvanceLastProcessedSourceLine(ulong lineNumber)
    {
        while (true)
        {
            ulong current = Volatile.Read(ref _lastProcessedSourceLine);
            if (lineNumber <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastProcessedSourceLine, lineNumber, current) == current)
            {
                return;
            }
        }
    }

    private async Task WatchExitAsync(IProcessHandle handle, ulong epoch, CancellationToken ct)
    {
        try
        {
            ProcessExitInfo exit = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            await onProcessExited(epoch, exit, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task CommitRefreshedAuthFileIfChangedAsync()
    {
        AccountAuthMaterial? launchedAuth = Interlocked.Exchange(ref _launchedAccountAuth, null);
        string? configDir = Interlocked.Exchange(ref _launchedConfigDirectory, null);
        if (launchedAuth is not { Kind: AccountAuthKind.AuthFile }
            || string.IsNullOrWhiteSpace(configDir)
            || _activeAccountId is not { } accountId)
        {
            return;
        }

        byte[]? updatedBytes = options.Driver.TryReadRefreshedAuthFile(configDir, launchedAuth);
        if (updatedBytes is not { Length: > 0 })
        {
            return;
        }

        if (options.OAuthRefreshCoordinator is { } coordinator)
        {
            _ = await coordinator.RefreshSingleFlightAsync(
                provider,
                accountId,
                (current, _) => Task.FromResult(new OAuthRefreshResult(
                    OAuthRefreshStatus.Refreshed,
                    (current ?? launchedAuth) with { SecretBytes = updatedBytes })),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (options.AccountCredentialStore is { } store)
        {
            _ = await store.TryCommitRefreshedAsync(
                launchedAuth with { SecretBytes = updatedBytes },
                launchedAuth.VersionTag,
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private (CancellationTokenSource? TimeoutCts, CancellationTokenSource? LinkedCts, CancellationToken Token) CreateTimeoutToken(
        TimeSpan timeout,
        CancellationToken outerCt)
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            return (null, null, outerCt);
        }

        CancellationTokenSource timeoutCts = new(timeout, timeProvider);
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt, timeoutCts.Token);
        return (timeoutCts, linkedCts, linkedCts.Token);
    }

    private static async Task AwaitQuietlyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
#pragma warning disable VSTHRD003
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException)
        {
        }
    }
}
