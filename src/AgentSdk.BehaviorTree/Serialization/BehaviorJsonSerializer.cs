using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// AOT-safe source-generated JSON serializer for Behavior Tree definitions, states, inputs, and JSON Schema export.
/// </summary>
public static class BehaviorJsonSerializer
{
    /// <summary>Serializes a <see cref="BehaviorTreeDefinition"/> to canonical JSON.</summary>
    public static string Serialize(BehaviorTreeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return JsonSerializer.Serialize(definition, BehaviorTreeJsonContext.Default.BehaviorTreeDefinition);
    }

    /// <summary>Deserializes a <see cref="BehaviorTreeDefinition"/> from JSON.</summary>
    public static BehaviorTreeDefinition DeserializeDefinition(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        return JsonSerializer.Deserialize(json, BehaviorTreeJsonContext.Default.BehaviorTreeDefinition)
            ?? throw new JsonException("Deserialized BehaviorTreeDefinition was null.");
    }

    /// <summary>Serializes a <see cref="BehaviorState"/> snapshot to canonical JSON.</summary>
    public static string SerializeState(BehaviorState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return JsonSerializer.Serialize(state, BehaviorTreeJsonContext.Default.BehaviorState);
    }

    /// <summary>Deserializes a <see cref="BehaviorState"/> snapshot from JSON.</summary>
    public static BehaviorState DeserializeState(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        return JsonSerializer.Deserialize(json, BehaviorTreeJsonContext.Default.BehaviorState)
            ?? throw new JsonException("Deserialized BehaviorState was null.");
    }

    /// <summary>Serializes a <see cref="BehaviorInput"/> event to canonical JSON.</summary>
    public static string SerializeInput(BehaviorInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return JsonSerializer.Serialize(input, BehaviorTreeJsonContext.Default.BehaviorInput);
    }

    /// <summary>Deserializes a <see cref="BehaviorInput"/> event from JSON.</summary>
    public static BehaviorInput DeserializeInput(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        return JsonSerializer.Deserialize(json, BehaviorTreeJsonContext.Default.BehaviorInput)
            ?? throw new JsonException("Deserialized BehaviorInput was null.");
    }

    /// <summary>Exports the JSON Schema describing <see cref="BehaviorTreeDefinition"/>.</summary>
    public static string ExportDefinitionJsonSchema() =>
        JsonSchemaExporter.GetJsonSchemaAsNode(
            BehaviorTreeJsonContext.Default.BehaviorTreeDefinition).ToJsonString();

    internal static bool TryResolveTypeInfo<T>(JsonSerializerOptions options, out JsonTypeInfo<T>? info)
    {
#if NET11_0_OR_GREATER
        return options.TryGetTypeInfo<T>(out info);
#else
        if (options.TryGetTypeInfo(typeof(T), out JsonTypeInfo? raw) && raw is JsonTypeInfo<T> typed)
        {
            info = typed;
            return true;
        }

        info = null;
        return false;
#endif
    }
}
