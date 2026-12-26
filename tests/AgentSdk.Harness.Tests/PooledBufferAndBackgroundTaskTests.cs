using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Security;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Sandbox;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class PooledBufferAndBackgroundTaskTests
{
    private const string PlaceholderToken = "ph-pooled-buffer-token-001";

    private static string BuildSyntheticSecret() =>
        "sk-" + "fake-" + "pooled-" + "swap-secret-42";

    [Test]
    public async Task BackgroundTaskRunner_RunDetached_Does_Not_Leak_AsyncLocal_And_Restores_Caller_Flow()
    {
        AsyncLocal<string?> ambient = new() { Value = "caller-ambient-secret" };
        string? observedInTask = "sentinel";
        string? observedInGenericTask = "sentinel";

        Task detached = BackgroundTaskRunner.RunDetached(() =>
        {
            observedInTask = ambient.Value;
            return Task.CompletedTask;
        });

        await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
        await Assert.That(ambient.Value).IsEqualTo("caller-ambient-secret");

        Task<string?> detachedGeneric = BackgroundTaskRunner.RunDetached(() =>
            Task.FromResult<string?>(ambient.Value));

        await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
        await Assert.That(ambient.Value).IsEqualTo("caller-ambient-secret");

        await detached.ConfigureAwait(false);
        observedInGenericTask = await detachedGeneric.ConfigureAwait(false);

        await Assert.That(observedInTask).IsNull();
        await Assert.That(observedInGenericTask).IsNull();
        await Assert.That(ambient.Value).IsEqualTo("caller-ambient-secret");
    }

    [Test]
    public async Task BackgroundTaskRunner_CreateDetachedTimer_Does_Not_Leak_AsyncLocal_And_Restores_Caller_Flow()
    {
        AsyncLocal<string?> ambient = new() { Value = "timer-ambient-value" };
        TaskCompletionSource<string?> callbackObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using ITimer timer = BackgroundTaskRunner.CreateDetachedTimer(
            TimeProvider.System,
            state =>
            {
                AsyncLocal<string?> local = (AsyncLocal<string?>)state!;
                _ = callbackObserved.TrySetResult(local.Value);
            },
            ambient,
            TimeSpan.FromMilliseconds(15),
            Timeout.InfiniteTimeSpan);

        await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
        await Assert.That(ambient.Value).IsEqualTo("timer-ambient-value");

        string? observed = await callbackObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(observed).IsNull();
        await Assert.That(ambient.Value).IsEqualTo("timer-ambient-value");
    }

    [Test]
    public async Task PooledBufferWriter_Grows_Beyond_128KiB_Zeroes_Secrets_And_Guards_Double_Dispose()
    {
        TrackingArrayPool pool = new();
        byte[] lastReturned = [];
        PooledBufferWriter writer = new(256, pool);

        const int totalBytes = 192 * 1024;
        byte[] expected = new byte[totalBytes];
        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] = (byte)(i % 251 + 1);
        }

        int offset = 0;
        while (offset < expected.Length)
        {
            int chunk = Math.Min(4096, expected.Length - offset);
            Span<byte> dest = writer.GetSpan(chunk);
            expected.AsSpan(offset, chunk).CopyTo(dest);
            writer.Advance(chunk);
            offset += chunk;
        }

        await Assert.That(writer.WrittenCount).IsEqualTo(totalBytes);
        await Assert.That(writer.WrittenSpan.SequenceEqual(expected)).IsTrue();
        await Assert.That(writer.WrittenMemory.Span.SequenceEqual(expected)).IsTrue();
        await Assert.That(pool.RentCount).IsGreaterThan(1);

        writer.Dispose();
        writer.Dispose(); // Double-dispose must be a no-op.

        await Assert.That(pool.ReturnCount).IsEqualTo(pool.RentCount);
        await Assert.That(pool.ActiveCount).IsEqualTo(0);

        lastReturned = pool.LastReturned ?? [];
        await Assert.That(lastReturned.Length).IsGreaterThanOrEqualTo(totalBytes);
        await Assert.That(lastReturned.AsSpan(0, totalBytes).IndexOfAnyExcept((byte)0)).IsEqualTo(-1);

        await Assert.That(() => _ = writer.WrittenMemory).Throws<ObjectDisposedException>();
        await Assert.That(() => _ = writer.WrittenSpan.Length).Throws<ObjectDisposedException>();
        await Assert.That(() => _ = writer.GetMemory(1)).Throws<ObjectDisposedException>();
        await Assert.That(() => _ = writer.GetSpan(1).Length).Throws<ObjectDisposedException>();
        await Assert.That(() => writer.Advance(0)).Throws<ObjectDisposedException>();
        await Assert.That(writer.Clear).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task PooledBufferWriter_Clear_Zeroes_Written_Bytes_And_Resets_Count()
    {
        using PooledBufferWriter writer = new(64);
        byte[] payload = Encoding.UTF8.GetBytes("secret-bytes-to-wipe");
        Span<byte> span = writer.GetSpan(payload.Length);
        payload.CopyTo(span);
        writer.Advance(payload.Length);

        await Assert.That(writer.WrittenCount).IsEqualTo(payload.Length);
        writer.Clear();
        await Assert.That(writer.WrittenCount).IsEqualTo(0);
        await Assert.That(writer.WrittenMemory.IsEmpty).IsTrue();
    }

    [Test]
    public async Task EgressCredentialSwapProxy_Sanitizes_Large_Plain_And_Chunked_Response_Over_128KiB()
    {
        string realSecret = BuildSyntheticSecret();
        string filler = new('A', 70 * 1024);
        string plainBody = $"{{\"start\":\"{realSecret}\",\"pad1\":\"{filler}\",\"mid\":\"{realSecret}\",\"pad2\":\"{filler}\",\"end\":\"{realSecret}\"}}";
        await Assert.That(Encoding.UTF8.GetByteCount(plainBody)).IsGreaterThan(128 * 1024);

        string expectedSanitizedBody = plainBody.Replace(realSecret, "[REDACTED]", StringComparison.Ordinal);

        EchoHttpServer upstream = await EchoHttpServer.StartAsync(reqText =>
            BuildLargeUpstreamResponse(reqText, plainBody, realSecret)).ConfigureAwait(false);
        await using (upstream.ConfigureAwait(false))
        {
            EgressCredentialSwapRule[] rules =
            [
                new("api.example.test", "Authorization", PlaceholderToken, "api-key", "Bearer "),
            ];
            StaticCredentialResolver resolver = new("api-key", realSecret);

            EgressCredentialSwapProxy proxy = await EgressCredentialSwapProxy.StartForTestingAsync(
                rules,
                resolver,
                secretLookup: null,
                allowedPort: upstream.Port,
                allowedScheme: "http",
                allowLoopback: true,
                dnsResolver: static (_, _) => ValueTask.FromResult<IPAddress[]>([IPAddress.Loopback])).ConfigureAwait(false);
            await using (proxy.ConfigureAwait(false))
            {
                string[] paths = ["/plain", "/chunked"];
                foreach (string path in paths)
                {
                    string request = $"GET http://api.example.test:{upstream.Port}{path} HTTP/1.1\r\n"
                        + $"Host: api.example.test:{upstream.Port}\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n";
                    string response = await SendRawHttpRequestAsync(proxy.Port, request).ConfigureAwait(false);

                    int separator = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    await Assert.That(separator).IsGreaterThan(0);

                    string headers = response[..separator];
                    string body = response[(separator + 4)..];

                    await Assert.That(headers).StartsWith("HTTP/1.1 200 OK");
                    await Assert.That(headers).DoesNotContain(realSecret);
                    await Assert.That(headers).Contains("X-Echo-Secret: [REDACTED]");
                    await Assert.That(body).DoesNotContain(realSecret);
                    await Assert.That(body).IsEqualTo(expectedSanitizedBody);
                }
            }
        }
    }

    private static string BuildLargeUpstreamResponse(string reqText, string plainBody, string realSecret)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(plainBody);
        if (reqText.Contains("/chunked", StringComparison.Ordinal))
        {
            StringBuilder chunked = new(bodyBytes.Length + 256);
            const int chunkSize = 16 * 1024;
            for (int i = 0; i < plainBody.Length; i += chunkSize)
            {
                string part = plainBody.Substring(i, Math.Min(chunkSize, plainBody.Length - i));
                int partBytes = Encoding.UTF8.GetByteCount(part);
                chunked.Append(partBytes.ToString("x", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("\r\n")
                    .Append(part)
                    .Append("\r\n");
            }

            chunked.Append("0\r\n\r\n");
            return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX-Echo-Secret: {realSecret}\r\n"
                + $"Transfer-Encoding: chunked\r\nConnection: close\r\n\r\n{chunked}";
        }

        return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX-Echo-Secret: {realSecret}\r\n"
            + $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n{plainBody}";
    }

    [Test]
    public async Task LoopbackSocketServer_Caps_Concurrent_Clients_And_Drains_On_Dispose()
    {
        TaskCompletionSource releaseClients = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int activeCount = 0;
        int maxObserved = 0;
        TaskCompletionSource twoAccepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        LoopbackSocketServer server = LoopbackSocketServer.StartTcpLoopback(
            async (socket, ct) =>
            {
                int current = Interlocked.Increment(ref activeCount);
                UpdateMax(ref maxObserved, current);
                if (current == 2)
                {
                    _ = twoAccepted.TrySetResult();
                }

                try
                {
                    await releaseClients.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref activeCount);
                    socket.Dispose();
                }
            },
            backlog: 2);

        using Socket c1 = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket c2 = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket c3 = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        await c1.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
        await c2.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
        await twoAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        await c3.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
        byte[] probe = new byte[1];
        int bytesRead = await c3.ReceiveAsync(probe).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(bytesRead).IsEqualTo(0);
        await Assert.That(Volatile.Read(ref maxObserved)).IsEqualTo(2);

        _ = releaseClients.TrySetResult();
        await server.DisposeAsync().ConfigureAwait(false);
        await Assert.That(Volatile.Read(ref activeCount)).IsEqualTo(0);
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, candidate, current) != current);
    }

    private static async Task<string> SendRawHttpRequestAsync(int port, string rawRequest)
    {
        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        using NetworkStream stream = new(client, ownsSocket: false);
        byte[] reqBytes = Encoding.ASCII.GetBytes(rawRequest);
        await stream.WriteAsync(reqBytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);

        using MemoryStream response = new();
        byte[] buffer = new byte[16 * 1024];
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await response.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(response.ToArray());
    }

    private sealed class TrackingArrayPool : ArrayPool<byte>
    {
        private int _rentCount;
        private int _returnCount;

        public int RentCount => Volatile.Read(ref _rentCount);

        public int ReturnCount => Volatile.Read(ref _returnCount);

        public int ActiveCount => RentCount - ReturnCount;

        public byte[]? LastReturned { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _rentCount);
            return new byte[minimumLength];
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            if (clearArray)
            {
                Array.Clear(array);
            }

            LastReturned = array;
            Interlocked.Increment(ref _returnCount);
        }
    }

    private sealed class StaticCredentialResolver(string expectedKey, string secret) : ICredentialResolver
    {
        public ValueTask<string?> ResolveSecretAsync(string key, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>(string.Equals(key, expectedKey, StringComparison.Ordinal) ? secret : null);
    }

    private sealed class EchoHttpServer : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly Func<string, string> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        private EchoHttpServer(Socket listener, int port, Func<string, string> handler)
        {
            _listener = listener;
            Port = port;
            _handler = handler;
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
        }

        public int Port { get; }

        public static Task<EchoHttpServer> StartAsync(Func<string, string> handler)
        {
            Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(16);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
            return Task.FromResult(new EchoHttpServer(listener, port, handler));
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Dispose();
            try
            {
#pragma warning disable VSTHRD003 // Awaiting background listener loop owned by this test server during disposal.
                await _loopTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }

            _cts.Dispose();
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }

                using (client)
                {
                    using NetworkStream stream = new(client, ownsSocket: false);
                    byte[] buffer = new byte[8192];
                    int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        continue;
                    }

                    string req = Encoding.ASCII.GetString(buffer, 0, read);
                    string resp = _handler(req);
                    byte[] respBytes = Encoding.UTF8.GetBytes(resp);
                    await stream.WriteAsync(respBytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }
}
