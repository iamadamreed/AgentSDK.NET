using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentSdk.Statechart;

/// <summary>
/// Computes deterministic SHA-256 hashes over canonical JSON representations of
/// <see cref="MachineDefinition"/> instances without runtime reflection.
/// </summary>
internal static class MachineDefinitionHasher
{
    public static string ComputeHash(MachineDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id"u8, definition.Id);
            writer.WriteString("version"u8, definition.Version);
            writer.WriteString("initialStateId"u8, definition.InitialStateId);
            WriteOptionalString(writer, "globalParkEvent"u8, definition.GlobalParkEvent);
            WriteOptionalString(writer, "globalResumeEvent"u8, definition.GlobalResumeEvent);
            WriteOptionalString(writer, "globalAbortEvent"u8, definition.GlobalAbortEvent);
            WriteOptionalString(writer, "globalEscalateEvent"u8, definition.GlobalEscalateEvent);
            WriteOptionalString(writer, "globalClockEvent"u8, definition.GlobalClockEvent);
            WriteOptionalGuard(writer, "globalResumeGuard"u8, definition.GlobalResumeGuard);
            WriteStates(writer, definition.States);
            WriteTransitions(writer, definition.Transitions);
            writer.WriteEndObject();
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer.WrittenSpan, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static void WriteStates(Utf8JsonWriter writer, IReadOnlyDictionary<string, StateNode> states)
    {
        writer.WritePropertyName("states"u8);
        writer.WriteStartArray();
        foreach (string key in states.Keys.Order(StringComparer.Ordinal))
        {
            StateNode node = states[key];
            writer.WriteStartObject();
            writer.WriteString("key"u8, key);
            writer.WriteString("id"u8, node.Id);
            writer.WriteString("kind"u8, node.Kind.ToString());
            WriteOptionalString(writer, "initialChildId"u8, node.InitialChildId);
            WriteOptionalString(writer, "parentId"u8, node.ParentId);
            WriteStringArray(writer, "childIds"u8, node.ChildIds);
            WriteOptionalString(writer, "description"u8, node.Description);
            WriteOptionalString(writer, "requiredStageGate"u8, node.RequiredStageGate);
            WriteOptionalString(writer, "agentSlug"u8, node.AgentSlug);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteTransitions(Utf8JsonWriter writer, IReadOnlyList<TransitionDefinition> transitions)
    {
        writer.WritePropertyName("transitions"u8);
        writer.WriteStartArray();
        for (int i = 0; i < transitions.Count; i++)
        {
            TransitionDefinition t = transitions[i];
            writer.WriteStartObject();
            writer.WriteString("eventName"u8, t.EventName);
            writer.WriteString("sourceStateId"u8, t.SourceStateId);
            writer.WriteString("targetStateId"u8, t.TargetStateId);
            WriteOptionalGuard(writer, "guard"u8, t.Guard);
            WriteOptionalString(writer, "incrementRetryKey"u8, t.IncrementRetryKey);
            WriteOptionalString(writer, "markGatePassed"u8, t.MarkGatePassed);
            writer.WriteBoolean("clearPassedGates"u8, t.ClearPassedGates);
            WriteOptionalString(writer, "requiredArtifactAdded"u8, t.RequiredArtifactAdded);
            if (t.BudgetCostUsd is { } cost)
            {
                writer.WriteNumber("budgetCostUsd"u8, cost);
            }

            writer.WritePropertyName("effects"u8);
            writer.WriteStartArray();
            for (int j = 0; j < t.Effects.Count; j++)
            {
                JsonSerializer.Serialize(writer, t.Effects[j], StatechartJsonContext.Default.MachineEffect);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteOptionalGuard(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, TransitionGuardSpec? guard)
    {
        if (guard is null)
        {
            return;
        }

        writer.WritePropertyName(propertyName);
        writer.WriteStartObject();
        if (guard.MaxRetries is { } maxRetries)
        {
            writer.WriteNumber("maxRetries"u8, maxRetries);
        }

        WriteOptionalString(writer, "retryCounterKey"u8, guard.RetryCounterKey);
        if (guard.MinRemainingBudgetUsd is { } minBudget)
        {
            writer.WriteNumber("minRemainingBudgetUsd"u8, minBudget);
        }

        WriteStringArray(writer, "requiredArtifacts"u8, guard.RequiredArtifacts);
        WriteStringArray(writer, "requiredPassedGates"u8, guard.RequiredPassedGates);
        WriteOptionalString(writer, "customGuardName"u8, guard.CustomGuardName);
        WriteOptionalString(writer, "requiredActorRole"u8, guard.RequiredActorRole);
        writer.WriteEndObject();
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(propertyName, value);
        }
    }

    private static void WriteStringArray(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, IReadOnlyList<string> values)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        for (int i = 0; i < values.Count; i++)
        {
            writer.WriteStringValue(values[i]);
        }

        writer.WriteEndArray();
    }
}
