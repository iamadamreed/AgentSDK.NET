namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Envelope carrying volatile live client fanout events (for example <c>ContentDeltaEvent</c>
/// or <c>FlowControlEvent</c>) over Core NATS <c>&lt;p&gt;.dev.&lt;clientId&gt;.live</c>.
/// </summary>
/// <param name="SessionId">Identifier of the session emitting the volatile event.</param>
/// <param name="Kind">Logical event kind discriminator.</param>
/// <param name="Payload">Serialized event payload bytes.</param>
public sealed record NatsClientLiveEnvelope(
    string SessionId,
    string Kind,
    byte[] Payload);
