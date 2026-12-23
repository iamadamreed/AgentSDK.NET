namespace AgentSdk.Hosting.Processes.Rpc;

/// <summary>
/// Represents a JSON-RPC 2.0 error object returned by a peer or produced by a request handler.
/// </summary>
/// <param name="Code">The integer JSON-RPC error code.</param>
/// <param name="Message">A short human-readable error message.</param>
/// <param name="DataJson">Optional raw JSON payload carrying additional error details.</param>
public sealed record JsonRpcError(int Code, string Message, string? DataJson = null);
