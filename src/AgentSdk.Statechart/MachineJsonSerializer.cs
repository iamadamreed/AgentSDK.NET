using System.Text.Json;

namespace AgentSdk.Statechart;

/// <summary>
/// AOT-safe JSON serialization helpers for statechart definitions, runtime states, inputs, and results.
/// </summary>
public static class MachineJsonSerializer
{
    /// <summary>
    /// Serializes a <see cref="MachineDefinition"/> to JSON using source-generated metadata.
    /// </summary>
    /// <param name="definition">The machine definition to serialize.</param>
    /// <returns>The serialized JSON string.</returns>
    public static string Serialize(MachineDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return JsonSerializer.Serialize(definition, StatechartJsonContext.Default.MachineDefinition);
    }

    /// <summary>
    /// Deserializes a <see cref="MachineDefinition"/> from JSON using source-generated metadata.
    /// </summary>
    /// <param name="json">The JSON string to deserialize.</param>
    /// <returns>The deserialized machine definition.</returns>
    public static MachineDefinition DeserializeDefinition(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, StatechartJsonContext.Default.MachineDefinition)
            ?? throw new JsonException("Deserialized MachineDefinition was null.");
    }

    /// <summary>
    /// Serializes a <see cref="MachineState"/> snapshot to JSON using source-generated metadata.
    /// </summary>
    /// <param name="state">The runtime state snapshot to serialize.</param>
    /// <returns>The serialized JSON string.</returns>
    public static string SerializeState(MachineState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return JsonSerializer.Serialize(state, StatechartJsonContext.Default.MachineState);
    }

    /// <summary>
    /// Deserializes a <see cref="MachineState"/> snapshot from JSON using source-generated metadata.
    /// </summary>
    /// <param name="json">The JSON string to deserialize.</param>
    /// <returns>The deserialized runtime state snapshot.</returns>
    public static MachineState DeserializeState(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, StatechartJsonContext.Default.MachineState)
            ?? throw new JsonException("Deserialized MachineState was null.");
    }

    /// <summary>
    /// Serializes a <see cref="MachineInput"/> to JSON using source-generated metadata.
    /// </summary>
    /// <param name="input">The machine input to serialize.</param>
    /// <returns>The serialized JSON string.</returns>
    public static string SerializeInput(MachineInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return JsonSerializer.Serialize(input, StatechartJsonContext.Default.MachineInput);
    }

    /// <summary>
    /// Deserializes a <see cref="MachineInput"/> from JSON using source-generated metadata.
    /// </summary>
    /// <param name="json">The JSON string to deserialize.</param>
    /// <returns>The deserialized machine input.</returns>
    public static MachineInput DeserializeInput(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, StatechartJsonContext.Default.MachineInput)
            ?? throw new JsonException("Deserialized MachineInput was null.");
    }

    /// <summary>
    /// Serializes a <see cref="MachineTransitionResult"/> to JSON using source-generated metadata.
    /// </summary>
    /// <param name="result">The transition result to serialize.</param>
    /// <returns>The serialized JSON string.</returns>
    public static string SerializeResult(MachineTransitionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.Serialize(result, StatechartJsonContext.Default.MachineTransitionResult);
    }

    /// <summary>
    /// Deserializes a <see cref="MachineTransitionResult"/> from JSON using source-generated metadata.
    /// </summary>
    /// <param name="json">The JSON string to deserialize.</param>
    /// <returns>The deserialized transition result.</returns>
    public static MachineTransitionResult DeserializeResult(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, StatechartJsonContext.Default.MachineTransitionResult)
            ?? throw new JsonException("Deserialized MachineTransitionResult was null.");
    }
}
