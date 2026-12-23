using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Acp;

/// <summary>
/// Shared base class for Agent Client Protocol (ACP v1) harness drivers.
/// Validates MCP transport support and initiates a non-blocking ACP JSON-RPC 2.0 handshake.
/// </summary>
/// <remarks>
/// <see cref="OpenConnectionAsync"/> uses a signaling writer wrapper to wait only until the initial
/// <c>initialize</c> frame is written to stdin — not until the agent responds on stdout — preventing
/// deadlocks when the caller starts reading stdout only after <see cref="OpenConnectionAsync"/> returns.
/// </remarks>
public abstract class AcpHarnessDriverBase : HarnessDriverBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AcpHarnessDriverBase"/> class.
    /// </summary>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    protected AcpHarnessDriverBase(TimeProvider? timeProvider = null)
    {
        TimeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets the time provider used by connections created by this driver.</summary>
    protected TimeProvider TimeProvider { get; }

    /// <summary>Gets a value indicating whether stdio MCP servers are supported by this driver.</summary>
    protected virtual bool SupportsStdioMcp => StaticCapabilities.SupportsStdioMcp;

    /// <summary>Gets a value indicating whether legacy SSE MCP servers are supported by this driver.</summary>
    protected virtual bool SupportsLegacySseMcp => false;

    /// <inheritdoc />
    public override async Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(permissionCallback);
        ct.ThrowIfCancellationRequested();

        ValidateSpec(spec);

        FirstWriteSignalingLineWriter signalingWriter = new(stdin);
        AcpHarnessConnectionBase? connection = null;
        JsonRpcConnection rpc = new(
            signalingWriter,
            new ForwardingRequestHandler(() => connection),
            (method, parameters, token) => connection is null
                ? ValueTask.CompletedTask
                : connection.HandleNotificationAsync(method, parameters, token));

        connection = CreateAcpConnection(spec, rpc, permissionCallback);
        try
        {
            connection.StartInitialize();
            await signalingWriter.WaitForFirstWriteAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            rpc.Dispose();
            connection.Dispose();
            throw;
        }

        return connection;
    }

    /// <inheritdoc />
    protected override void ValidateSpec(HarnessStartSpec spec)
    {
        base.ValidateSpec(spec);

        foreach (McpServerConfig server in spec.McpServers)
        {
            switch (server.Transport)
            {
                case McpTransportKind.Stdio when !SupportsStdioMcp:
                    throw new CapabilityNotSupportedException(ProviderId, "mcp_stdio");
                case McpTransportKind.LegacySse when !SupportsLegacySseMcp:
                    throw new CapabilityNotSupportedException(ProviderId, "mcp_sse");
                case McpTransportKind.StreamableHttp when !StaticCapabilities.SupportsHttpMcp:
                    throw new CapabilityNotSupportedException(ProviderId, "mcp_http");
            }
        }
    }

    /// <summary>
    /// Creates the provider-specific ACP connection wrapping the supplied <see cref="JsonRpcConnection"/>.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="rpc">The JSON-RPC 2.0 connection bound to process stdin.</param>
    /// <param name="permissionCallback">The runtime tool-permission callback.</param>
    /// <returns>The initialized ACP connection instance.</returns>
    protected abstract AcpHarnessConnectionBase CreateAcpConnection(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback);

    private sealed class ForwardingRequestHandler(Func<AcpHarnessConnectionBase?> getConnection)
        : IJsonRpcRequestHandler
    {
        public ValueTask<ReadOnlyMemory<byte>> HandleRequestAsync(
            string method,
            JsonElement parameters,
            CancellationToken ct = default)
        {
            AcpHarnessConnectionBase? connection = getConnection();
            if (connection is null)
            {
                throw new JsonRpcException(
                    new JsonRpcError(-32603, "ACP connection is not initialized."),
                    method);
            }

            return connection.HandleInboundRequestAsync(method, parameters, ct);
        }
    }

    private sealed class FirstWriteSignalingLineWriter(ILineWriter inner) : ILineWriter
    {
        private readonly TaskCompletionSource _firstWriteCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _signaled;

        public Task WaitForFirstWriteAsync(CancellationToken ct) =>
            _firstWriteCompleted.Task.WaitAsync(ct);

        public async ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
        {
            try
            {
                await inner.WriteLineAsync(line, ct).ConfigureAwait(false);
                if (Interlocked.Exchange(ref _signaled, 1) == 0)
                {
                    _firstWriteCompleted.TrySetResult();
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _signaled, 1) == 0)
                {
                    _firstWriteCompleted.TrySetException(ex);
                }

                throw;
            }
        }
    }
}
