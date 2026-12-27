using System.Diagnostics;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Zero-cost ambient <see cref="AsyncLocal{T}"/> diagnostic tap for observing or shadow-substituting
/// Behavior Tree reducer ticks without altering production code paths when unarmed.
/// </summary>
public sealed class BehaviorTreeTap : IDisposable
{
    private static readonly AsyncLocal<BehaviorTreeTap?> Current = new();
    private static int s_armed;

    private readonly BehaviorTreeTap? _previous;
    private readonly List<BehaviorTapCall> _calls = [];
    private readonly List<BehaviorTapCall> _answers = [];
    private readonly Lock _gate = new();
    private Func<BehaviorTapCall, BehaviorTapCall>? _substitute;
    private bool _disposed;

    private BehaviorTreeTap(Func<BehaviorTapCall, BehaviorTapCall>? substitute)
    {
        _substitute = substitute;
        _previous = Current.Value;
        Current.Value = this;
        Interlocked.Increment(ref s_armed);
    }

    /// <summary>Gets all calls observed by this tap in execution order.</summary>
    public IReadOnlyList<BehaviorTapCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Gets all answers produced by the tap substitute or engine in execution order.</summary>
    public IReadOnlyList<BehaviorTapCall> Answers
    {
        get
        {
            lock (_gate)
            {
                return [.. _answers];
            }
        }
    }

    /// <summary>Gets the first exception thrown by a substitute callback, which automatically disarmed substitution.</summary>
    public Exception? SubstituteFault { get; private set; }

    /// <summary>Gets a value indicating whether any observed tick exceeded its step budget.</summary>
    public bool BudgetExceeded { get; private set; }

    internal static bool IsArmed => Volatile.Read(ref s_armed) != 0;

    internal static BehaviorTreeTap? Active => IsArmed ? Current.Value : null;

    /// <summary>Begins an ambient Behavior Tree tap scope.</summary>
    public static BehaviorTreeTap Begin(Func<BehaviorTapCall, BehaviorTapCall>? substitute = null) =>
        new(substitute);

    internal BehaviorStepResult<BehaviorState> Execute(
        BehaviorTreeDefinition definition,
        BehaviorState inputState,
        BehaviorInput input,
        Func<BehaviorStepResult<BehaviorState>> invoke)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        BehaviorStepResult<BehaviorState> result = invoke();
        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTimestamp);

        bool budgetHit = IsBudgetExceeded(result);
        BehaviorTapCall recorded = new(definition, inputState, input, result, elapsed, budgetHit);
        BehaviorTapCall answer = ApplySubstitute(recorded);

        lock (_gate)
        {
            _calls.Add(recorded);
            _answers.Add(answer);
            if (budgetHit || answer.BudgetExceeded)
            {
                BudgetExceeded = true;
            }
        }

        return answer.Result ?? result;
    }

    private BehaviorTapCall ApplySubstitute(BehaviorTapCall recorded)
    {
        Func<BehaviorTapCall, BehaviorTapCall>? sub = Volatile.Read(ref _substitute);
        if (sub is null)
        {
            return recorded;
        }

        try
        {
            return sub(recorded);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SubstituteFault ??= ex;
            Volatile.Write(ref _substitute, null);
            return recorded;
        }
    }

    private static bool IsBudgetExceeded(BehaviorStepResult<BehaviorState> result)
    {
        for (int i = 0; i < result.Effects.Count; i++)
        {
            if (result.Effects[i] is EscalateEffect esc &&
                string.Equals(esc.NodeId, "engine/budget", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Restores the previous ambient tap scope and releases the armed counter.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Current.Value = _previous;
        Interlocked.Decrement(ref s_armed);
    }
}
