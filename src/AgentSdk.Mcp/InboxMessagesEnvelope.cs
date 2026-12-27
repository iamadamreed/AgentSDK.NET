using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

internal sealed record InboxMessagesEnvelope(
    [property: JsonPropertyOrder(0)] IReadOnlyList<InboxMessageItem> Messages);
