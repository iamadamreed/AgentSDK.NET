using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.BehaviorTree;

internal sealed class NextTargetJsonConverter : JsonConverter<NextTarget>
{
    public override NextTarget Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected string for NextTarget, got {reader.TokenType}.");
        }

        if (!reader.HasValueSequence)
        {
            ReadOnlySpan<byte> utf8 = reader.ValueSpan;
            if (utf8.SequenceEqual("succeed"u8))
            {
                return new(FlowDirective.Succeed, null);
            }

            if (utf8.SequenceEqual("fail"u8))
            {
                return new(FlowDirective.Fail, null);
            }

            if (utf8.SequenceEqual("retry"u8))
            {
                return new(FlowDirective.Retry, null);
            }

            if (utf8.SequenceEqual("park"u8))
            {
                return new(FlowDirective.Park, null);
            }

            if (utf8.SequenceEqual("resume"u8))
            {
                return new(FlowDirective.Resume, null);
            }

            if (utf8.SequenceEqual("complete"u8))
            {
                return new(FlowDirective.Complete, null);
            }

            if (utf8.SequenceEqual("escalate"u8))
            {
                return new(FlowDirective.Escalate, null);
            }

            if (utf8.SequenceEqual("abort"u8))
            {
                return new(FlowDirective.Abort, null);
            }
        }

        string token = reader.GetString() ?? string.Empty;
        return NextTarget.Parse(token);
    }

    public override void Write(
        Utf8JsonWriter writer,
        NextTarget value,
        JsonSerializerOptions options)
    {
        switch (value.Directive)
        {
            case FlowDirective.Succeed:
                writer.WriteStringValue("succeed"u8);
                return;
            case FlowDirective.Fail:
                writer.WriteStringValue("fail"u8);
                return;
            case FlowDirective.Retry:
                writer.WriteStringValue("retry"u8);
                return;
            case FlowDirective.Park:
                writer.WriteStringValue("park"u8);
                return;
            case FlowDirective.Resume:
                writer.WriteStringValue("resume"u8);
                return;
            case FlowDirective.Complete:
                writer.WriteStringValue("complete"u8);
                return;
            case FlowDirective.Escalate:
                writer.WriteStringValue("escalate"u8);
                return;
            case FlowDirective.Abort:
                writer.WriteStringValue("abort"u8);
                return;
            default:
                writer.WriteStringValue(value.TargetNodeName ?? "escalate");
                return;
        }
    }
}
