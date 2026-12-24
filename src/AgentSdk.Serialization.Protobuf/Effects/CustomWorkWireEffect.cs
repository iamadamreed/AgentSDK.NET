namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire payload carrying custom typed work data.
/// </summary>
/// <param name="PayloadType">The logical type identifier of the custom payload.</param>
/// <param name="PayloadJson">The serialized JSON payload body.</param>
public sealed record CustomWorkWireEffect(string PayloadType, string PayloadJson);
