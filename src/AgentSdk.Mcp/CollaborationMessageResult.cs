namespace AgentSdk.Mcp;

/// <summary>
/// Result returned when sending a governed cross-model collaboration message.
/// </summary>
/// <param name="Status">Delivery status (for example <c>"delivered"</c> or <c>"queued"</c>).</param>
/// <param name="MessageId">Unique identifier of the governed message.</param>
/// <param name="HopRemaining">Remaining hop budget after sending this message.</param>
public sealed record CollaborationMessageResult(
    string Status,
    string MessageId,
    int HopRemaining);
