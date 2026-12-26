namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Schedules background ThreadPool tasks and timers with <see cref="ExecutionContext"/> flow
/// suppressed so caller <see cref="AsyncLocal{T}"/> values never leak into long-lived loops
/// or periodic callbacks.
/// </summary>
internal static class BackgroundTaskRunner
{
    /// <summary>
    /// Runs <paramref name="work"/> on the ThreadPool without flowing the caller's <see cref="ExecutionContext"/>.
    /// </summary>
#pragma warning disable VSTHRD200 // Mirrors Task.Run naming; schedules detached ThreadPool work synchronously without an async state machine.
    internal static Task RunDetached(Func<Task> work)
#pragma warning restore VSTHRD200
    {
        ArgumentNullException.ThrowIfNull(work);

        if (!ExecutionContext.IsFlowSuppressed())
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(work);
            }
        }

        return Task.Run(work);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the ThreadPool without flowing the caller's <see cref="ExecutionContext"/>.
    /// </summary>
#pragma warning disable VSTHRD200 // Mirrors Task.Run naming; schedules detached ThreadPool work synchronously without an async state machine.
    internal static Task<T> RunDetached<T>(Func<Task<T>> work)
#pragma warning restore VSTHRD200
    {
        ArgumentNullException.ThrowIfNull(work);

        if (!ExecutionContext.IsFlowSuppressed())
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(work);
            }
        }

        return Task.Run(work);
    }

    /// <summary>
    /// Creates an <see cref="ITimer"/> on <paramref name="timeProvider"/> without flowing the
    /// caller's <see cref="ExecutionContext"/> into timer callbacks.
    /// </summary>
    internal static ITimer CreateDetachedTimer(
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
