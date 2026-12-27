using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.BehaviorTree;

internal sealed class CuePatternJsonConverter : JsonConverter<CuePattern>
{
    public override CuePattern Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return CuePattern.FromCue(reader.GetString() ?? string.Empty);
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            List<string> cues = [];
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return new CuePattern(cues);
                }

                if (reader.TokenType != JsonTokenType.String)
                {
                    throw new JsonException($"Expected cue string inside array, got {reader.TokenType}.");
                }

                cues.Add(reader.GetString() ?? string.Empty);
            }

            throw new JsonException("Unterminated CuePattern array.");
        }

        throw new JsonException($"Expected string or array of strings for CuePattern, got {reader.TokenType}.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        CuePattern value,
        JsonSerializerOptions options)
    {
        int count = value.Count;
        if (count == 1)
        {
            writer.WriteStringValue(value.GetAt(0));
            return;
        }

        writer.WriteStartArray();
        for (int i = 0; i < count; i++)
        {
            writer.WriteStringValue(value.GetAt(i));
        }

        writer.WriteEndArray();
    }
}
