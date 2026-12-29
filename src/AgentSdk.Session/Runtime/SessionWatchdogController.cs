using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Session.Runtime;

/// <summary>
/// Manages session idle, stall, turn-timeout, process-uptime, and session-lifetime watchdog timers,
/// deferral while waiting for human input, and graceful-to-hard termination escalation.
/// </summary>
internal sealed class SessionWatchdogController(
    SessionRuntimeOptions options,
    AgentProviderId provider,
    TimeProvider timeProvider,
    Action onIdleFired,
    Action<ulong, SessionWatchdogController.WatchdogReason, string?> onWatchdogExpired)
{
    internal enum WatchdogReason
    {
        TurnStall = 0,
        TurnTimeout = 1,
        MaxProcessUptime = 2,
        MaxSessionLifetime = 3,
        BackgroundTaskHoldTimeout = 4,
        AutonomousTurnGraceExpired = 5,
    }

    private static readonly TimeSpan KillGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TerminateGracePeriod = TimeSpan.FromSeconds(2);
    private static readonly TimerCallback WatchdogTimerCallback = static state =>
    {
        WatchdogTimerState s = (WatchdogTimerState)state!;
        s.Owner.OnWatchdogTimerFired(s.Epoch, s.Reason, s.TurnId);
    };

    private ITimer? _idleTimer;
    private ITimer? _stallTimer;
    private ulong _stallTimerEpoch;
    private string? _stallTimerTurnId;
    private ITimer? _turnTimeoutTimer;
    private ITimer? _processUptimeTimer;
    private ITimer? _sessionLifetimeTimer;
    private ITimer? _backgroundTaskHoldTimer;
    private DateTimeOffset? _backgroundHoldStartedAtUtc;
    private ulong _backgroundTaskHoldEpoch;
    private string? _backgroundTaskHoldToken;
    private ITimer? _autonomousTurnGraceTimer;
    private ulong _autonomousTurnGraceEpoch;
    private string? _autonomousTurnGraceToken;
    private bool _sessionLifetimeDeferred;
    private bool _stallCheckDeferred;
    private bool _turnTimeoutDeferred;

    public bool IsBackgroundTaskHoldArmed => _backgroundTaskHoldTimer is not null;

    public bool IsInAutonomousTurnGraceWindow => _autonomousTurnGraceTimer is not null;

    public void ArmIdleTimer(bool closed, bool hasProcess)
    {
        DisposeIdleTimer();

        if (options.IdleSleepTimeout is not { } timeout
            || timeout <= TimeSpan.Zero
            || timeout == Timeout.InfiniteTimeSpan
            || closed
            || !hasProcess)
        {
            return;
        }

        _idleTimer = BackgroundTaskRunner.CreateDetachedTimer(
            timeProvider,
            static state => ((SessionWatchdogController)state!).OnIdleTimerFired(),
            state: this,
            timeout,
            Timeout.InfiniteTimeSpan);
    }

    public void ArmTurnWatchdogs(ulong epoch, string turnId, TimeSpan turnTimeout)
    {
        DisposeTurnWatchdogs();

        if (options.TurnStallTimeout > TimeSpan.Zero && options.TurnStallTimeout != Timeout.InfiniteTimeSpan)
        {
            _stallTimerEpoch = epoch;
            _stallTimerTurnId = turnId;
            _stallTimer = BackgroundTaskRunner.CreateDetachedTimer(
                timeProvider,
                WatchdogTimerCallback,
                state: new WatchdogTimerState(this, epoch, WatchdogReason.TurnStall, turnId),
                options.TurnStallTimeout,
                Timeout.InfiniteTimeSpan);
        }

        if (turnTimeout > TimeSpan.Zero && turnTimeout != Timeout.InfiniteTimeSpan)
        {
            _turnTimeoutTimer = BackgroundTaskRunner.CreateDetachedTimer(
                timeProvider,
                WatchdogTimerCallback,
                state: new WatchdogTimerState(this, epoch, WatchdogReason.TurnTimeout, turnId),
                turnTimeout,
                Timeout.InfiniteTimeSpan);
        }
    }

    public void ArmProcessUptimeTimer(ulong epoch)
    {
        DisposeProcessUptimeTimer();
        if (options.MaxProcessUptime is { } maxUptime
            && maxUptime > TimeSpan.Zero
            && maxUptime != Timeout.InfiniteTimeSpan)
        {
            _processUptimeTimer = BackgroundTaskRunner.CreateDetachedTimer(
                timeProvider,
                WatchdogTimerCallback,
                state: new WatchdogTimerState(this, epoch, WatchdogReason.MaxProcessUptime, TurnId: null),
                maxUptime,
                Timeout.InfiniteTimeSpan);
        }
    }

    public void ArmSessionLifetimeTimer()
    {
        if (options.MaxSessionLifetime is { } maxLife
            && maxLife > TimeSpan.Zero
            && maxLife != Timeout.InfiniteTimeSpan)
        {
            _sessionLifetimeTimer = BackgroundTaskRunner.CreateDetachedTimer(
                timeProvider,
                static state => ((SessionWatchdogController)state!).OnWatchdogTimerFired(0, WatchdogReason.MaxSessionLifetime, null),
                state: this,
                maxLife,
                Timeout.InfiniteTimeSpan);
        }
    }

    public void RearmStallTimer(ulong epoch, string turnId, TimeSpan delay)
    {
        TimeSpan safeDelay = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(50);
        if (_stallTimer is { } existing
            && _stallTimerEpoch == epoch
            && string.Equals(_stallTimerTurnId, turnId, StringComparison.Ordinal))
        {
            existing.Change(safeDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        Interlocked.Exchange(ref _stallTimer, null)?.Dispose();
        _stallTimerEpoch = epoch;
        _stallTimerTurnId = turnId;
        _stallTimer = BackgroundTaskRunner.CreateDetachedTimer(
            timeProvider,
            WatchdogTimerCallback,
            state: new WatchdogTimerState(this, epoch, WatchdogReason.TurnStall, turnId),
            safeDelay,
            Timeout.InfiniteTimeSpan);
    }

    public void DeferTurnTimeout()
    {
        _turnTimeoutDeferred = true;
        Interlocked.Exchange(ref _turnTimeoutTimer, null)?.Dispose();
    }

    public void DeferStallCheck()
    {
        _stallCheckDeferred = true;
        Interlocked.Exchange(ref _stallTimer, null)?.Dispose();
    }

    public void DeferSessionLifetime()
    {
        _sessionLifetimeDeferred = true;
        Interlocked.Exchange(ref _sessionLifetimeTimer, null)?.Dispose();
    }

    public bool TryConsumeDeferredSessionLifetime()
    {
        if (!_sessionLifetimeDeferred)
        {
            return false;
        }

        _sessionLifetimeDeferred = false;
        return true;
    }

    public bool TryConsumeDeferredTurnWatchdogs()
    {
        if (!_stallCheckDeferred && !_turnTimeoutDeferred)
        {
            return false;
        }

        _stallCheckDeferred = false;
        _turnTimeoutDeferred = false;
        return true;
    }

    public void DisposeIdleTimer()
    {
        Interlocked.Exchange(ref _idleTimer, null)?.Dispose();
    }

    public void DisposeTurnWatchdogs()
    {
        _stallTimerEpoch = 0;
        _stallTimerTurnId = null;
        Interlocked.Exchange(ref _stallTimer, null)?.Dispose();
        Interlocked.Exchange(ref _turnTimeoutTimer, null)?.Dispose();
    }

    public void DisposeProcessUptimeTimer()
    {
        Interlocked.Exchange(ref _processUptimeTimer, null)?.Dispose();
    }

    public bool TryArmBackgroundTaskHoldTimer(
        ulong epoch,
        bool closed,
        bool hasProcess,
        out bool alreadyExpired,
        DateTimeOffset? holdOriginUtc = null)
    {
        alreadyExpired = false;
        if (options.BackgroundTaskHoldTimeout <= TimeSpan.Zero
            || options.BackgroundTaskHoldTimeout == Timeout.InfiniteTimeSpan
            || closed
            || !hasProcess)
        {
            return false;
        }

        if (_backgroundTaskHoldTimer is not null && _backgroundTaskHoldEpoch == epoch)
        {
            return true;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        if (_backgroundHoldStartedAtUtc is not { } started)
        {
            started = holdOriginUtc is { } origin && origin <= now ? origin : now;
            _backgroundHoldStartedAtUtc = started;
        }

        TimeSpan remaining = options.BackgroundTaskHoldTimeout - (now - started);
        if (remaining <= TimeSpan.Zero)
        {
            DisposeBackgroundTaskHoldTimer(resetDeadline: true);
            alreadyExpired = true;
            return false;
        }

        DisposeBackgroundTaskHoldTimer(resetDeadline: false);
        string token = Guid.NewGuid().ToString("N");
        _backgroundTaskHoldEpoch = epoch;
        _backgroundTaskHoldToken = token;
        _backgroundTaskHoldTimer = BackgroundTaskRunner.CreateDetachedTimer(
            timeProvider,
            WatchdogTimerCallback,
            state: new WatchdogTimerState(this, epoch, WatchdogReason.BackgroundTaskHoldTimeout, token),
            remaining,
            Timeout.InfiniteTimeSpan);
        return true;
    }

    public void PauseBackgroundTaskHoldTimer()
    {
        DisposeBackgroundTaskHoldTimer(resetDeadline: false);
    }

    public void DisposeBackgroundTaskHoldTimer(bool resetDeadline = true)
    {
        _backgroundTaskHoldEpoch = 0;
        _backgroundTaskHoldToken = null;
        if (resetDeadline)
        {
            _backgroundHoldStartedAtUtc = null;
        }

        Interlocked.Exchange(ref _backgroundTaskHoldTimer, null)?.Dispose();
    }

    public bool TryConsumeHoldTimer(ulong epoch, string? token)
    {
        if (epoch != _backgroundTaskHoldEpoch
            || string.IsNullOrEmpty(token)
            || !string.Equals(token, _backgroundTaskHoldToken, StringComparison.Ordinal))
        {
            return false;
        }

        DisposeBackgroundTaskHoldTimer(resetDeadline: true);
        return true;
    }

    public bool ArmAutonomousTurnGraceTimer(ulong epoch, bool closed, bool hasProcess)
    {
        DisposeAutonomousTurnGraceTimer();
        if (options.AutonomousTurnGraceWindow <= TimeSpan.Zero
            || options.AutonomousTurnGraceWindow == Timeout.InfiniteTimeSpan
            || closed
            || !hasProcess)
        {
            return false;
        }

        string token = Guid.NewGuid().ToString("N");
        _autonomousTurnGraceEpoch = epoch;
        _autonomousTurnGraceToken = token;
        _autonomousTurnGraceTimer = BackgroundTaskRunner.CreateDetachedTimer(
            timeProvider,
            WatchdogTimerCallback,
            state: new WatchdogTimerState(this, epoch, WatchdogReason.AutonomousTurnGraceExpired, token),
            options.AutonomousTurnGraceWindow,
            Timeout.InfiniteTimeSpan);
        return true;
    }

    public void DisposeAutonomousTurnGraceTimer()
    {
        _autonomousTurnGraceEpoch = 0;
        _autonomousTurnGraceToken = null;
        Interlocked.Exchange(ref _autonomousTurnGraceTimer, null)?.Dispose();
    }

    public bool TryConsumeGraceTimer(ulong epoch, string? token)
    {
        if (epoch != _autonomousTurnGraceEpoch
            || string.IsNullOrEmpty(token)
            || !string.Equals(token, _autonomousTurnGraceToken, StringComparison.Ordinal))
        {
            return false;
        }

        DisposeAutonomousTurnGraceTimer();
        return true;
    }

    public void DisposeBackgroundTaskTimers()
    {
        DisposeBackgroundTaskHoldTimer(resetDeadline: true);
        DisposeAutonomousTurnGraceTimer();
    }

    public void DisposeAllTimers()
    {
        DisposeIdleTimer();
        DisposeTurnWatchdogs();
        DisposeProcessUptimeTimer();
        DisposeBackgroundTaskTimers();
        Interlocked.Exchange(ref _sessionLifetimeTimer, null)?.Dispose();
    }

    public async Task TerminateWithEscalationAsync(
        IHarnessConnection? conn,
        IProcessHandle? handle,
        CancellationToken ct)
    {
        if (conn is not null)
        {
            try
            {
                await conn.CancelTurnAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or ObjectDisposedException or TimeoutException)
            {
            }
        }

        if (handle is null)
        {
            return;
        }

        if (await WaitForProcessExitOrDelayAsync(handle, KillGracePeriod, ct).ConfigureAwait(false))
        {
            return;
        }

        await SendSignalQuietlyAsync(handle, ProcessSignal.Terminate, ct).ConfigureAwait(false);
        if (await WaitForProcessExitOrDelayAsync(handle, TerminateGracePeriod, ct).ConfigureAwait(false))
        {
            return;
        }

        await SendSignalQuietlyAsync(handle, ProcessSignal.Kill, ct).ConfigureAwait(false);
    }

    public void RecordWatchdogKill(string reasonTag)
    {
        AgentSdkDiagnostics.ProcessWatchdogKills.Add(
            1,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, provider.Value),
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.WatchdogReasonTag, reasonTag));
    }

    private async Task<bool> WaitForProcessExitOrDelayAsync(IProcessHandle handle, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            Task<ProcessExitInfo> exitTask = handle.WaitForExitAsync(ct);
            Task delayTask = Task.Delay(delay, timeProvider, ct);
            Task finished = await Task.WhenAny(exitTask, delayTask).ConfigureAwait(false);
            return ReferenceEquals(finished, exitTask);
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    private static async Task SendSignalQuietlyAsync(IProcessHandle handle, ProcessSignal signal, CancellationToken ct)
    {
        try
        {
            await handle.SignalAsync(signal, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or ObjectDisposedException or TimeoutException)
        {
        }
    }

    private void OnIdleTimerFired() => onIdleFired();

    private void OnWatchdogTimerFired(ulong epoch, WatchdogReason reason, string? turnId) =>
        onWatchdogExpired(epoch, reason, turnId);

    private sealed record WatchdogTimerState(
        SessionWatchdogController Owner,
        ulong Epoch,
        WatchdogReason Reason,
        string? TurnId);
}
