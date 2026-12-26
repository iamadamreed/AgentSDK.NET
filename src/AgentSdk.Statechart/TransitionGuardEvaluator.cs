using System.Globalization;

namespace AgentSdk.Statechart;

/// <summary>
/// Evaluates declarative (<see cref="TransitionGuardSpec"/>) and named custom guards for transitions
/// and global resume operations.
/// </summary>
internal sealed class TransitionGuardEvaluator
{
    private readonly Dictionary<string, Func<MachineContext, MachineInput, bool>> _customGuards;

    public TransitionGuardEvaluator(
        IReadOnlyDictionary<string, Func<MachineContext, MachineInput, bool>>? customGuards = null)
    {
        _customGuards = customGuards is null
            ? new Dictionary<string, Func<MachineContext, MachineInput, bool>>(StringComparer.Ordinal)
            : new Dictionary<string, Func<MachineContext, MachineInput, bool>>(customGuards, StringComparer.Ordinal);
    }

    public static string GetEffectiveRetryKey(TransitionDefinition transition) =>
        transition.Guard?.RetryCounterKey
        ?? transition.IncrementRetryKey
        ?? $"{transition.SourceStateId}->{transition.TargetStateId}:{transition.EventName}";

    public string? EvaluateGlobalResumeGuard(
        MachineDefinition definition,
        string parkedFrom,
        MachineContext nextContext,
        MachineInput input)
    {
        if (definition.GlobalResumeGuard is null)
        {
            return null;
        }

        TransitionDefinition synthetic = new()
        {
            EventName = input.EventName,
            SourceStateId = "Parked",
            TargetStateId = parkedFrom,
            Guard = definition.GlobalResumeGuard,
        };

        return EvaluateGuard(synthetic, nextContext, input);
    }

    public string? EvaluateGuard(
        TransitionDefinition transition,
        MachineContext context,
        MachineInput input)
    {
        TransitionGuardSpec? guard = transition.Guard;
        if (guard is null)
        {
            return null;
        }

        if (guard.MaxRetries is { } maxRetries)
        {
            string retryKey = GetEffectiveRetryKey(transition);
            int currentRetry = context.RetryCounts.GetValueOrDefault(retryKey, 0);
            if (currentRetry >= maxRetries)
            {
                return $"Retry limit reached for '{retryKey}' ({currentRetry.ToString(CultureInfo.InvariantCulture)}/{maxRetries.ToString(CultureInfo.InvariantCulture)}).";
            }
        }

        if (guard.MinRemainingBudgetUsd is { } minBudget &&
            context.RemainingBudgetUsd < minBudget)
        {
            return $"Insufficient budget: remaining {context.RemainingBudgetUsd.ToString("0.00", CultureInfo.InvariantCulture)} USD < required {minBudget.ToString("0.00", CultureInfo.InvariantCulture)} USD.";
        }

        for (int i = 0; i < guard.RequiredArtifacts.Count; i++)
        {
            string artifact = guard.RequiredArtifacts[i];
            if (!context.PresentArtifacts.Contains(artifact))
            {
                return $"Missing required artifact '{artifact}'.";
            }
        }

        for (int i = 0; i < guard.RequiredPassedGates.Count; i++)
        {
            string gate = guard.RequiredPassedGates[i];
            if (!context.PassedGates.Contains(gate))
            {
                return $"Required gate '{gate}' has not passed.";
            }
        }

        if (!string.IsNullOrEmpty(guard.CustomGuardName))
        {
            if (!_customGuards.TryGetValue(guard.CustomGuardName, out Func<MachineContext, MachineInput, bool>? predicate))
            {
                return $"Custom guard '{guard.CustomGuardName}' is not registered.";
            }

            if (!predicate(context, input))
            {
                return $"Custom guard '{guard.CustomGuardName}' returned false.";
            }
        }

        if (!string.IsNullOrWhiteSpace(guard.RequiredActorRole))
        {
            return EvaluateActorRoleGuard(guard.RequiredActorRole, context, input);
        }

        return null;
    }

    private static string? EvaluateActorRoleGuard(
        string requiredRole,
        MachineContext context,
        MachineInput input)
    {
        if (string.IsNullOrWhiteSpace(input.By))
        {
            return $"Transition requires actor role '{requiredRole}'.";
        }

        if (string.Equals(requiredRole, "owner", StringComparison.OrdinalIgnoreCase)
            && context.Variables.TryGetValue("owner", out string? owner)
            && !string.IsNullOrWhiteSpace(owner))
        {
            return string.Equals(input.By, owner, StringComparison.Ordinal)
                ? null
                : $"Actor '{input.By}' does not match owner '{owner}'.";
        }

        return string.Equals(input.By, requiredRole, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Actor '{input.By}' does not match required role '{requiredRole}'.";
    }
}
