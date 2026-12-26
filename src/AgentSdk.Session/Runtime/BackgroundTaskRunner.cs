namespace AgentSdk.Session.Runtime;

/// <summary>
/// Launches detached background tasks and timers without capturing the caller's <see cref="ExecutionContext"/>.
/// </summary>
internal static class BackgroundTaskRunner
{
    // Intentionally named RunDetached (not *Async) to match Task.Run semantics.
#pragma warning disable VSTHRD200
    public static Task RunDetached(Func<Task> action)
#pragma warning restore VSTHRD200
    {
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
