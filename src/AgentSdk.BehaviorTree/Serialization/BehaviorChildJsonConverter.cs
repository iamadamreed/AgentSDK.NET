using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.BehaviorTree;

internal sealed class BehaviorChildJsonConverter : JsonConverter<BehaviorChild>
{
    public override BehaviorChild Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? refName = reader.GetString();
            return BehaviorChild.FromRef(refName ?? string.Empty);
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            BehaviorNode? node = JsonSerializer.Deserialize(
                ref reader,
                BehaviorTreeJsonContext.Default.BehaviorNode);
            return node is null
                ? throw new JsonException("Inline BehaviorChild node cannot be null.")
                : BehaviorChild.FromNode(node);
        }

        throw new JsonException($"Expected string node reference or inline node object, got {reader.TokenType}.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        BehaviorChild value,
        JsonSerializerOptions options)
    {
        if (value.RefName is not null)
        {
            writer.WriteStringValue(value.RefName);
            return;
        }

        if (value.InlineNode is not null)
        {
            JsonSerializer.Serialize(
                writer,
                value.InlineNode,
                BehaviorTreeJsonContext.Default.BehaviorNode);
            return;
        }

        writer.WriteNullValue();
    }
}
