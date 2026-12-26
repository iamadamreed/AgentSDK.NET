using System.Diagnostics.CodeAnalysis;

namespace AgentSdk.Nats.Telemetry;

internal static class BackgroundTaskRunner
{
    [SuppressMessage(
        "Usage",
        "VSTHRD200:Use \"Async\" suffix for async methods",
        Justification = "Matches Task.Run factory semantics for spawning detached background work.")]
    public static Task RunDetached(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!ExecutionContext.IsFlowSuppressed())
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(action, CancellationToken.None);
            }
        }

        return Task.Run(action, CancellationToken.None);
    }

    public static ITimer CreateDetachedTimer(
        TimeProvider timeProvider,
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(callback);

        if (!ExecutionContext.IsFlowSuppressed())
        {
            using (ExecutionContext.SuppressFlow())
            {
                return timeProvider.CreateTimer(callback, state, dueTime, period);
            }
        }

        return timeProvider.CreateTimer(callback, state, dueTime, period);
    }
}
