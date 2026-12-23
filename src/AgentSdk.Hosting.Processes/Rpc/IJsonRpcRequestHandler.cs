using System.Text.Json;

namespace AgentSdk.Hosting.Processes.Rpc;

/// <summary>
/// Handles inbound JSON-RPC 2.0 requests received from a remote peer.
/// </summary>
public interface IJsonRpcRequestHandler
{
    /// <summary>
    /// Processes an inbound JSON-RPC request and returns raw UTF-8 JSON for the <c>result</c> member.
    /// </summary>
    /// <param name="method">The requested RPC method name.</param>
    /// <param name="parameters">The cloned <c>params</c> JSON element (empty object when omitted).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Raw UTF-8 JSON bytes representing the response <c>result</c> value.</returns>
    ValueTask<ReadOnlyMemory<byte>> HandleRequestAsync(
        string method,
        JsonElement parameters,
        CancellationToken ct = default);
}
