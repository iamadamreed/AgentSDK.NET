using System.Diagnostics;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Nats.Telemetry;
using AgentSdk.WorkQueue;
using NATS.Client.JetStream;

namespace AgentSdk.Nats.Queue;

internal sealed class ActiveLeaseState(
    WorkLease lease,
    INatsJSMsg<byte[]> message,
    Activity? activity,
    bool hasAdmissionSlot)
{
    private ITimer? _heartbeatTimer;
    private int _stopped;
    private int _inFlightTick;
    private int _admissionHeld = hasAdmissionSlot ? 1 : 0;

    public WorkLease Lease { get; } = lease;

    public INatsJSMsg<byte[]> Message { get; } = message;

    public void StartHeartbeat(TimeProvider timeProvider, TimeSpan interval)
    {
        _heartbeatTimer = BackgroundTaskRunner.CreateDetachedTimer(
            timeProvider,
            static state => ((ActiveLeaseState)state!).OnTick(),
            this,
            interval,
            interval);
    }

    public void StopHeartbeat()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
        }
    }

    public bool TryReleaseAdmissionSlot() => Interlocked.Exchange(ref _admissionHeld, 0) != 0;

    public void CompleteActivity(bool succeeded, string? error)
    {
        if (activity is null)
        {
            return;
        }

        if (!succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Error, error);
            if (!string.IsNullOrWhiteSpace(error))
            {
                activity.SetTag(AgentSdkDiagnostics.ErrorTypeTag, error);
            }
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }

        activity.Dispose();
    }

    private void OnTick()
    {
        if (Volatile.Read(ref _stopped) != 0 || Interlocked.CompareExchange(ref _inFlightTick, 1, 0) != 0)
        {
            return;
        }

        _ = SendProgressAsync();
    }

    private async Task SendProgressAsync()
    {
        try
        {
            if (Volatile.Read(ref _stopped) == 0)
            {
                await Message.AckProgressAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Transient disconnect or already acknowledged; next tick or terminal Ack/Nack handles cleanup.
        }
        finally
        {
            Volatile.Write(ref _inFlightTick, 0);
        }
    }
}
