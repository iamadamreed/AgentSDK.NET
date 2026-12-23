using AgentSdk.Abstractions.Errors;

namespace AgentSdk.Hosting.Processes.Rpc;

/// <summary>
/// Raised when a JSON-RPC 2.0 request fails with an error response from the remote peer.
/// </summary>
public sealed class JsonRpcException : AgentSdkException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="JsonRpcException"/> class.
    /// </summary>
    /// <param name="error">The JSON-RPC error payload.</param>
    /// <param name="method">Optional method name associated with the failed request.</param>
    public JsonRpcException(JsonRpcError error, string? method = null)
        : base(
            AgentErrorCode.ProtocolError,
            isTransient: false,
            FormatMessage(error, method))
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
        Method = method;
    }

    /// <summary>
    /// Gets the JSON-RPC error object returned by the peer.
    /// </summary>
    public JsonRpcError Error { get; }

    /// <summary>
    /// Gets the optional method name of the failed request.
    /// </summary>
    public string? Method { get; }

    private static string FormatMessage(JsonRpcError error, string? method)
    {
        ArgumentNullException.ThrowIfNull(error);
        return method is null
            ? $"JSON-RPC error {error.Code}: {error.Message}"
            : $"JSON-RPC error {error.Code} invoking '{method}': {error.Message}";
    }
}
