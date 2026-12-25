using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Security;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Sandbox;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class M12HookShimAndCredentialSwapTests
{
    private const string PlaceholderToken = "ph-opaque-token-001";

    private static string BuildSyntheticSecret() =>
        "sk-" + "fake-" + "m12-" + "credential-swap-secret-999";

    [Test]
    public async Task EgressCredentialSwapProxy_Swaps_Placeholder_And_Redacts_Response_Secrets()
    {
        string realSecret = BuildSyntheticSecret();
        string? capturedAuthHeader = null;
        EchoHttpServer upstream = await EchoHttpServer.StartAsync(reqText =>
        {
            capturedAuthHeader = ExtractHeader(reqText, "Authorization");
            string body = $"{{\"echo\":\"{realSecret}\"}}";
            return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX-Echo-Secret: {realSecret}\r\n"
                + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
        }).ConfigureAwait(false);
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
                string request = $"GET http://api.example.test:{upstream.Port}/v1/data HTTP/1.1\r\n"
                    + $"Host: api.example.test:{upstream.Port}\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n";
                string response = await SendRawHttpRequestAsync(proxy.Port, request).ConfigureAwait(false);

                await Assert.That(response).StartsWith("HTTP/1.1 200 OK");
                await Assert.That(capturedAuthHeader).IsEqualTo($"Bearer {realSecret}");
                await Assert.That(capturedAuthHeader).DoesNotContain(PlaceholderToken);
                await Assert.That(response).DoesNotContain(realSecret);
                await Assert.That(response).Contains("[REDACTED]");
            }
        }
    }

    [Test]
    public async Task EgressCredentialSwapProxy_Blocks_Mismatched_Host_Port_Scheme_And_Subdomain()
    {
        int resolverCalls = 0;
        int upstreamHits = 0;
        EchoHttpServer upstream = await EchoHttpServer.StartAsync(_ =>
        {
            Interlocked.Increment(ref upstreamHits);
            return "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        }).ConfigureAwait(false);
        await using (upstream.ConfigureAwait(false))
        {
            EgressCredentialSwapRule[] rules =
            [
                new("api.example.test", "Authorization", PlaceholderToken, "api-key", "Bearer "),
            ];

            EgressCredentialSwapProxy proxy = await EgressCredentialSwapProxy.StartForTestingAsync(
                rules,
                credentialResolver: null,
                secretLookup: (_, _) =>
                {
                    Interlocked.Increment(ref resolverCalls);
                    return ValueTask.FromResult<string?>(BuildSyntheticSecret());
                },
                allowedPort: upstream.Port,
                allowedScheme: "http",
                allowLoopback: true,
                dnsResolver: static (_, _) => ValueTask.FromResult<IPAddress[]>([IPAddress.Loopback])).ConfigureAwait(false);
            await using (proxy.ConfigureAwait(false))
            {
                int wrongPort = upstream.Port == 65535 ? upstream.Port - 1 : upstream.Port + 1;
                string[] blockedRequests =
                [
                    $"GET http://evil.example.test:{upstream.Port}/v1 HTTP/1.1\r\nHost: evil.example.test:{upstream.Port}\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n",
                    $"GET http://sub.api.example.test:{upstream.Port}/v1 HTTP/1.1\r\nHost: sub.api.example.test:{upstream.Port}\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n",
                    $"GET http://api.example.test:{wrongPort}/v1 HTTP/1.1\r\nHost: api.example.test:{wrongPort}\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n",
                    $"GET https://api.example.test:{upstream.Port}/v1 HTTP/1.1\r\nHost: api.example.test:{upstream.Port}\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n",
                    $"GET http://api.example.test:{upstream.Port}/v1 HTTP/1.1\r\nHost: api.example.test:{upstream.Port}\r\nAuthorization: Bearer wrong-token\r\n\r\n",
                    $"GET http://api.example.test:{upstream.Port}/v1 HTTP/1.1\r\nHost: api.example.test:{upstream.Port}\r\n\r\n",
                    $"CONNECT api.example.test:{upstream.Port} HTTP/1.1\r\nHost: api.example.test:{upstream.Port}\r\n\r\n",
                ];

                foreach (string req in blockedRequests)
                {
                    string resp = await SendRawHttpRequestAsync(proxy.Port, req).ConfigureAwait(false);
                    await Assert.That(resp).StartsWith("HTTP/1.1 403 Forbidden");
                }

                await Assert.That(resolverCalls).IsEqualTo(0);
                await Assert.That(upstreamHits).IsEqualTo(0);
            }
        }
    }

    [Test]
    public async Task EgressCredentialSwapProxy_Blocks_Ssrf_And_Mixed_Dns_Rebinding()
    {
        IPAddress[][] blockedSets =
        [
            [new([10, 0, 0, 1])],
            [new([100, 64, 0, 1])],
            [new([169, 254, 169, 254])],
            [IPAddress.Loopback],
            [new([93, 184, 216, 34]), new([10, 0, 0, 1])],
        ];

        EgressCredentialSwapRule[] rules =
        [
            new("api.example.test", "Authorization", PlaceholderToken, "api-key", "Bearer "),
        ];

        foreach (IPAddress[] addresses in blockedSets)
        {
            int resolverCalls = 0;
            EgressCredentialSwapProxy proxy = await EgressCredentialSwapProxy.StartForTestingAsync(
                rules,
                credentialResolver: null,
                secretLookup: (_, _) =>
                {
                    Interlocked.Increment(ref resolverCalls);
                    return ValueTask.FromResult<string?>(BuildSyntheticSecret());
                },
                allowedPort: 443,
                allowedScheme: "https",
                allowLoopback: false,
                dnsResolver: (_, _) => ValueTask.FromResult(addresses)).ConfigureAwait(false);
            await using (proxy.ConfigureAwait(false))
            {
                string request = $"GET https://api.example.test/v1 HTTP/1.1\r\nHost: api.example.test\r\nAuthorization: Bearer {PlaceholderToken}\r\n\r\n";
                string response = await SendRawHttpRequestAsync(proxy.Port, request).ConfigureAwait(false);

                await Assert.That(response).StartsWith("HTTP/1.1 403 Forbidden");
                await Assert.That(resolverCalls).IsEqualTo(0);
            }
        }
    }

    [Test]
    public async Task EgressCredentialSwapProxy_Validates_Rules_And_Scrubs_Opaque_Secrets()
    {
        EgressCredentialSwapRule[] wildcardRule = [new("*.example.test", "Authorization", PlaceholderToken, "ref")];
        await Assert.That(async () => await EgressCredentialSwapProxy.StartAsync(wildcardRule).ConfigureAwait(false))
            .Throws<ArgumentException>();

        EgressCredentialSwapRule[] bareStarRule = [new("*", "Authorization", PlaceholderToken, "ref")];
        await Assert.That(async () => await EgressCredentialSwapProxy.StartAsync(bareStarRule).ConfigureAwait(false))
            .Throws<ArgumentException>();

        string opaqueSecret = "opaque-" + "secret-" + "value-" + "xyz123";
        string scrubbed = EgressCredentialSwapProxy.ScrubSecrets($"error leaking {opaqueSecret} and Bearer {opaqueSecret}", [opaqueSecret]);
        await Assert.That(scrubbed).DoesNotContain(opaqueSecret);
        await Assert.That(scrubbed).Contains("[REDACTED]");
    }

    [Test]
    public async Task UnixSocketToolHookShim_Allows_Supported_Events_And_Denies_Unsupported()
    {
        UnixSocketToolHookShim shim = await UnixSocketToolHookShim.StartAsync().ConfigureAwait(false);
        await using (shim.ConfigureAwait(false))
        {
            string[] validEvents = [ToolHookEvent.PreToolUse, ToolHookEvent.PostToolUse, ToolHookEvent.PostToolBatch];
            foreach (string eventType in validEvents)
            {
                ToolHookVerdict verdict = await UnixSocketToolHookShim.SendAsync(
                    shim.SocketPath,
                    new ToolHookEvent(eventType, ToolName: "Read", ToolCallId: "call-1", InputJson: "{}")).ConfigureAwait(false);
                await Assert.That(verdict.Allowed).IsTrue();
            }

            ToolHookVerdict unsupported = await UnixSocketToolHookShim.SendAsync(
                shim.SocketPath,
                new ToolHookEvent("UnknownEvent")).ConfigureAwait(false);
            await Assert.That(unsupported.Allowed).IsFalse();
        }
    }

    [Test]
    public async Task UnixSocketToolHookShim_Detects_Protected_File_Modification_Deletion_And_Creation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-m12-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string watchedFile = Path.Combine(tempDir, "protected.txt");
        string absentFile = Path.Combine(tempDir, "absent.txt");
        await File.WriteAllTextAsync(watchedFile, "baseline-content").ConfigureAwait(false);

        try
        {
            UnixSocketToolHookShim shim = await UnixSocketToolHookShim.StartAsync(
                protectedFiles: [watchedFile, absentFile]).ConfigureAwait(false);
            await using (shim.ConfigureAwait(false))
            {
                ToolHookVerdict clean = await UnixSocketToolHookShim.SendAsync(
                    shim.SocketPath,
                    new ToolHookEvent(ToolHookEvent.PreToolUse, "Bash", "1", "{}")).ConfigureAwait(false);
                await Assert.That(clean.Allowed).IsTrue();

                await File.WriteAllTextAsync(watchedFile, "tampered-content").ConfigureAwait(false);
                ToolHookVerdict modified = await UnixSocketToolHookShim.SendAsync(
                    shim.SocketPath,
                    new ToolHookEvent(ToolHookEvent.PostToolUse, "Bash", "2", "{}")).ConfigureAwait(false);
                await Assert.That(modified.Allowed).IsFalse();
                await Assert.That(modified.TamperedFiles).IsNotNull();
                await Assert.That(modified.TamperedFiles!).Contains(Path.GetFullPath(watchedFile));

                await File.WriteAllTextAsync(watchedFile, "baseline-content").ConfigureAwait(false);
                await File.WriteAllTextAsync(absentFile, "unexpected").ConfigureAwait(false);
                ToolHookVerdict created = await UnixSocketToolHookShim.SendAsync(
                    shim.SocketPath,
                    new ToolHookEvent(ToolHookEvent.PostToolBatch)).ConfigureAwait(false);
                await Assert.That(created.Allowed).IsFalse();
                await Assert.That(created.TamperedFiles!).Contains(Path.GetFullPath(absentFile));

                File.Delete(absentFile);
                File.Delete(watchedFile);
                ToolHookVerdict deleted = await UnixSocketToolHookShim.SendAsync(
                    shim.SocketPath,
                    new ToolHookEvent(ToolHookEvent.PreToolUse)).ConfigureAwait(false);
                await Assert.That(deleted.Allowed).IsFalse();
                await Assert.That(deleted.TamperedFiles!).Contains(Path.GetFullPath(watchedFile));
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Test]
    public async Task UnixSocketToolHookShim_Invokes_Permission_Callback_And_Redacts_Reason()
    {
        string secret = BuildSyntheticSecret();
        DenyPermissionCallback callback = new($"Denied token Bearer {secret}");

        UnixSocketToolHookShim shim = await UnixSocketToolHookShim.StartAsync(
            permissionCallback: callback).ConfigureAwait(false);
        await using (shim.ConfigureAwait(false))
        {
            ToolHookVerdict verdict = await UnixSocketToolHookShim.SendAsync(
                shim.SocketPath,
                new ToolHookEvent(ToolHookEvent.PreToolUse, "Bash", "call-deny", "{\"cmd\":\"ls\"}")).ConfigureAwait(false);

            await Assert.That(verdict.Allowed).IsFalse();
            await Assert.That(verdict.Reason).IsNotNull();
            await Assert.That(verdict.Reason!).DoesNotContain(secret);
            await Assert.That(verdict.Reason!).Contains("[REDACTED]");
        }
    }

    [Test]
    public async Task UnixSocketToolHookShim_Enforces_Bounded_Check_Timeout()
    {
        await Assert.That(async () =>
                await UnixSocketToolHookShim.StartAsync(checkTimeout: TimeSpan.FromSeconds(4)).ConfigureAwait(false))
            .Throws<ArgumentOutOfRangeException>();

        UnixSocketToolHookShim shim = await UnixSocketToolHookShim.StartAsync(
            checkCallback: static async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return ToolHookVerdict.Allow;
            },
            checkTimeout: TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
        await using (shim.ConfigureAwait(false))
        {
            Stopwatch sw = Stopwatch.StartNew();
            ToolHookVerdict verdict = await UnixSocketToolHookShim.SendAsync(
                shim.SocketPath,
                new ToolHookEvent(ToolHookEvent.PreToolUse, "Read")).ConfigureAwait(false);
            sw.Stop();

            await Assert.That(verdict.Allowed).IsFalse();
            await Assert.That(verdict.Reason).Contains("timed out");
            await Assert.That(sw.ElapsedMilliseconds).IsLessThan(2000);
        }
    }

    [Test]
    public async Task UnixSocketToolHookShim_NoOp_Ipc_Latency_Stays_Low()
    {
        UnixSocketToolHookShim shim = await UnixSocketToolHookShim.StartAsync().ConfigureAwait(false);
        await using (shim.ConfigureAwait(false))
        {
            using Socket client = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(shim.SocketPath)).ConfigureAwait(false);
            using NetworkStream stream = new(client, ownsSocket: false);
            byte[] payload = UnixSocketToolHookShim.SerializeEvent(new ToolHookEvent(ToolHookEvent.PreToolUse, "Read", "lat"));

            for (int i = 0; i < 3; i++)
            {
                await UnixSocketToolHookShim.WriteFrameAsync(stream, payload, CancellationToken.None).ConfigureAwait(false);
                _ = await UnixSocketToolHookShim.ReadLineAsync(stream, CancellationToken.None).ConfigureAwait(false);
            }

            double[] samplesMs = new double[20];
            for (int i = 0; i < samplesMs.Length; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                await UnixSocketToolHookShim.WriteFrameAsync(stream, payload, CancellationToken.None).ConfigureAwait(false);
                byte[]? reply = await UnixSocketToolHookShim.ReadLineAsync(stream, CancellationToken.None).ConfigureAwait(false);
                sw.Stop();
                samplesMs[i] = sw.Elapsed.TotalMilliseconds;
                await Assert.That(reply).IsNotNull();
                ToolHookVerdict verdict = UnixSocketToolHookShim.DeserializeVerdict(reply!);
                await Assert.That(verdict.Allowed).IsTrue();
            }

            Array.Sort(samplesMs);
            double medianMs = samplesMs[samplesMs.Length / 2];
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"UnixSocketToolHookShim no-op IPC median: {medianMs:F3} ms"));
            await Assert.That(medianMs).IsLessThanOrEqualTo(50.0);
        }
    }

    [Test]
    public async Task ClaudeHookConfigBuilder_Emits_Valid_OptIn_Stanzas_Only()
    {
        string disabled = ClaudeHookConfigBuilder.BuildSettingsJson("/usr/local/bin/agentsdk-hook");
        await Assert.That(disabled).IsEqualTo("{}");

        string preOnly = ClaudeHookConfigBuilder.BuildSettingsJson(
            "/usr/local/bin/agentsdk-hook --pre",
            enablePreToolUse: true);
        using (JsonDocument doc = JsonDocument.Parse(preOnly))
        {
            JsonElement hooks = doc.RootElement.GetProperty("hooks"u8);
            await Assert.That(hooks.TryGetProperty("PreToolUse"u8, out JsonElement preArray)).IsTrue();
            await Assert.That(hooks.TryGetProperty("PostToolUse"u8, out _)).IsFalse();
            JsonElement entry = preArray[0];
            await Assert.That(entry.GetProperty("matcher"u8).GetString()).IsEqualTo("*");
            JsonElement cmd = entry.GetProperty("hooks"u8)[0];
            await Assert.That(cmd.GetProperty("type"u8).GetString()).IsEqualTo("command");
            await Assert.That(cmd.GetProperty("command"u8).GetString()).IsEqualTo("/usr/local/bin/agentsdk-hook --pre");
        }

        string both = ClaudeHookConfigBuilder.BuildSettingsJson(
            "/usr/local/bin/agentsdk-hook",
            enablePreToolUse: true,
            enablePostToolUse: true,
            matcher: "Bash|Edit",
            timeoutSeconds: 3);
        using (JsonDocument doc = JsonDocument.Parse(both))
        {
            JsonElement hooks = doc.RootElement.GetProperty("hooks"u8);
            JsonElement postEntry = hooks.GetProperty("PostToolUse"u8)[0];
            await Assert.That(postEntry.GetProperty("matcher"u8).GetString()).IsEqualTo("Bash|Edit");
            await Assert.That(postEntry.GetProperty("hooks"u8)[0].GetProperty("timeout"u8).GetInt32()).IsEqualTo(3);
        }

        await Assert.That(() => ClaudeHookConfigBuilder.BuildSettingsJson("   ", enablePreToolUse: true))
            .Throws<ArgumentException>();
        await Assert.That(() => ClaudeHookConfigBuilder.BuildSettingsJson("hook", enablePreToolUse: true, timeoutSeconds: 0))
            .Throws<ArgumentOutOfRangeException>();
    }

    private static async Task<string> SendRawHttpRequestAsync(int port, string rawRequest)
    {
        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        using NetworkStream stream = new(client, ownsSocket: false);
        byte[] bytes = Encoding.ASCII.GetBytes(rawRequest);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);

        using MemoryStream ms = new();
        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await ms.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string? ExtractHeader(string rawRequest, string headerName)
    {
        string[] lines = rawRequest.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && string.Equals(line[..colon].Trim(), headerName, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class StaticCredentialResolver(string expectedKey, string secret) : ICredentialResolver
    {
        public ValueTask<string?> ResolveSecretAsync(string key, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>(string.Equals(key, expectedKey, StringComparison.Ordinal) ? secret : null);
    }

    private sealed class DenyPermissionCallback(string reason) : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(
            ToolPermissionRequest request,
            CancellationToken ct = default) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: false, Reason: reason));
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
