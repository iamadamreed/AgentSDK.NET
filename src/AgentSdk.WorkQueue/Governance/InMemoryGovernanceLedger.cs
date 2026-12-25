using System.Collections.Concurrent;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Thread-safe broker-free <see cref="IGovernanceLedger"/> implementation for local and test runs.
/// </summary>
public sealed class InMemoryGovernanceLedger : IGovernanceLedger
{
    private readonly ConcurrentDictionary<string, object> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GovernanceRunState> _states = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryGovernanceLedger"/>.
    /// </summary>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    public InMemoryGovernanceLedger(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<GovernanceRunState?> TryGetAsync(RunId rootRunId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_states.TryGetValue(rootRunId.Value, out GovernanceRunState? state) ? state : null);
    }

    /// <inheritdoc />
    public Task<GovernanceRunState> GetOrCreateAsync(
        RunId rootRunId,
        decimal initialBudgetUsd,
        int maxDepth = 3,
        int maxFanOut = 8,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object gate = GetGate(rootRunId);
        lock (gate)
        {
            if (_states.TryGetValue(rootRunId.Value, out GovernanceRunState? existing))
            {
                return Task.FromResult(existing);
            }

            GovernanceRunState created = new()
            {
                RootRunId = rootRunId,
                RemainingBudgetUsd = initialBudgetUsd,
                MaxDepth = maxDepth,
                MaxFanOut = maxFanOut,
                Revision = 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };
            _states[rootRunId.Value] = created;
            return Task.FromResult(created);
        }
    }

    /// <inheritdoc />
    public Task<GovernanceDecision> TryReserveSpawnAsync(
        RunId rootRunId,
        SessionId parentSessionId,
        int currentDepth,
        decimal requestedBudgetUsd,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object gate = GetGate(rootRunId);
        lock (gate)
        {
            if (!_states.TryGetValue(rootRunId.Value, out GovernanceRunState? state))
            {
                return Task.FromResult(GovernanceDecision.Deny($"Governance ledger not initialized for run '{rootRunId}'."));
            }

            if (state.IsCancelled)
            {
                return Task.FromResult(GovernanceDecision.Deny($"Run '{rootRunId}' is cancelled."));
            }

            if (currentDepth + 1 > state.MaxDepth)
            {
                return Task.FromResult(GovernanceDecision.Deny($"MaxDepth {state.MaxDepth} exceeded."));
            }

            int active = state.ActiveChildrenByParent.GetValueOrDefault(parentSessionId.Value);
            if (active + 1 > state.MaxFanOut)
            {
                return Task.FromResult(GovernanceDecision.Deny($"MaxFanOut {state.MaxFanOut} exceeded."));
            }

            if (requestedBudgetUsd < 0 || requestedBudgetUsd > state.RemainingBudgetUsd)
            {
                return Task.FromResult(GovernanceDecision.Deny("Insufficient remaining USD budget."));
            }

            Dictionary<string, int> updatedChildren = new(state.ActiveChildrenByParent, StringComparer.Ordinal)
            {
                [parentSessionId.Value] = active + 1,
            };

            _states[rootRunId.Value] = state with
            {
                RemainingBudgetUsd = state.RemainingBudgetUsd - requestedBudgetUsd,
                ActiveChildrenByParent = updatedChildren,
                Revision = state.Revision + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            return Task.FromResult(GovernanceDecision.Permit);
        }
    }

    /// <inheritdoc />
    public Task ReleaseChildAsync(RunId rootRunId, SessionId parentSessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object gate = GetGate(rootRunId);
        lock (gate)
        {
            if (_states.TryGetValue(rootRunId.Value, out GovernanceRunState? state)
                && state.ActiveChildrenByParent.TryGetValue(parentSessionId.Value, out int active)
                && active > 0)
            {
                Dictionary<string, int> updated = new(state.ActiveChildrenByParent, StringComparer.Ordinal)
                {
                    [parentSessionId.Value] = active - 1,
                };
                _states[rootRunId.Value] = state with
                {
                    ActiveChildrenByParent = updated,
                    Revision = state.Revision + 1,
                    UpdatedAtUtc = _timeProvider.GetUtcNow(),
                };
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> IncrementHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object gate = GetGate(rootRunId);
        lock (gate)
        {
            GovernanceRunState state = _states.GetOrAdd(rootRunId.Value, _ => new GovernanceRunState
            {
                RootRunId = rootRunId,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            });

            int next = state.HopCountBySession.GetValueOrDefault(sessionId.Value) + 1;
            Dictionary<string, int> updated = new(state.HopCountBySession, StringComparer.Ordinal)
            {
                [sessionId.Value] = next,
            };
            _states[rootRunId.Value] = state with
            {
                HopCountBySession = updated,
                Revision = state.Revision + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };
            return Task.FromResult(next);
        }
    }

    /// <inheritdoc />
    public Task ResetHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object gate = GetGate(rootRunId);
        lock (gate)
        {
            if (_states.TryGetValue(rootRunId.Value, out GovernanceRunState? state))
            {
                Dictionary<string, int> updated = new(state.HopCountBySession, StringComparer.Ordinal)
                {
                    [sessionId.Value] = 0,
                };
                _states[rootRunId.Value] = state with
                {
                    HopCountBySession = updated,
                    Revision = state.Revision + 1,
                    UpdatedAtUtc = _timeProvider.GetUtcNow(),
                };
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CancelRunAsync(RunId rootRunId, string reason, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object gate = GetGate(rootRunId);
        lock (gate)
        {
            GovernanceRunState state = _states.GetOrAdd(rootRunId.Value, _ => new GovernanceRunState
            {
                RootRunId = rootRunId,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            });
            _states[rootRunId.Value] = state with
            {
                IsCancelled = true,
                CancelReason = reason,
                Revision = state.Revision + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };
        }

        return Task.CompletedTask;
    }

    private object GetGate(RunId rootRunId) => _locks.GetOrAdd(rootRunId.Value, static _ => new object());
}
