namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload waking a session to drain unread inbox messages.
/// </summary>
/// <param name="LastAckedSeq">Last durably acknowledged inbox stream sequence cursor.</param>
/// <param name="SessionId">Recipient session identifier to wake.</param>
/// <param name="TriggerMessageId">Identifier of the message that triggered this wake.</param>
/// <param name="Urgent">Whether the triggering message was marked urgent.</param>
public sealed record WakeInboxWorkPayload(
    ulong LastAckedSeq,
    string SessionId,
    string TriggerMessageId,
    bool Urgent);
