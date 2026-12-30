using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Mcp;
using AgentSdk.Session.Permissions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class M10SsrfAndRedactionTests
{
    [Test]
    public async Task SsrfAddressClassifier_Blocks_All_NonPublic_IPv4_Ranges_And_Allows_Boundaries()
    {
        IPAddress[] blocked =
        [
            new([0, 0, 0, 0]),
            new([0, 1, 2, 3]),
            new([10, 0, 0, 1]),
            new([10, 255, 255, 254]),
            new([100, 64, 0, 1]),
            new([100, 100, 100, 200]),
            new([100, 127, 255, 254]),
            new([127, 0, 0, 1]),
            new([127, 0, 0, 2]),
            new([169, 254, 169, 254]),
            new([172, 16, 0, 1]),
            new([172, 31, 255, 254]),
            new([192, 0, 0, 1]),
            new([192, 0, 2, 1]),
            new([192, 168, 0, 1]),
            new([192, 168, 255, 254]),
            new([198, 18, 0, 1]),
            new([198, 19, 255, 254]),
            new([198, 51, 100, 1]),
            new([203, 0, 113, 1]),
            new([224, 0, 0, 1]),
            new([240, 0, 0, 1]),
            new([255, 255, 255, 255]),
        ];

        foreach (IPAddress ip in blocked)
        {
            await Assert.That(SsrfAddressClassifier.IsBlockedAddress(ip, allowLoopback: false, includeLocalInterfaces: true))
                .IsTrue();
        }

        IPAddress[] publicBoundaries =
        [
            new([1, 1, 1, 1]),
            new([93, 184, 216, 34]),
            new([100, 63, 255, 254]),
            new([100, 128, 0, 1]),
            new([172, 15, 255, 254]),
            new([172, 32, 0, 1]),
        ];

        foreach (IPAddress ip in publicBoundaries)
        {
            await Assert.That(SsrfAddressClassifier.IsBlockedAddress(ip, allowLoopback: false, includeLocalInterfaces: false))
                .IsFalse();
        }
    }

    [Test]
    public async Task SsrfAddressClassifier_Blocks_IPv6_Transition_And_Mapped_Ranges_And_Honors_Loopback()
    {
        IPAddress[] blockedV6 =
        [
            IPAddress.IPv6Any,
            IPAddress.IPv6None,
            IPAddress.Parse("fe80::1"),
            IPAddress.Parse("fc00::1"),
            IPAddress.Parse("fd00:ec2::254"),
            IPAddress.Parse("64:ff9b::a9fe:a9fe"),
            IPAddress.Parse("64:ff9b:1::1"),
            new([0x20, 0x02, 0x0A, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01]),
            IPAddress.Parse("2001:0000::1"),
            IPAddress.Parse("2001:db8::1"),
            IPAddress.Parse("100::1"),
            IPAddress.Parse("ff02::1"),
            new([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 10, 0, 0, 1]),
            new IPAddress([10, 0, 0, 1]).MapToIPv6(),
            new IPAddress([100, 64, 0, 1]).MapToIPv6(),
            new IPAddress([169, 254, 169, 254]).MapToIPv6(),
            new IPAddress([192, 168, 1, 1]).MapToIPv6(),
        ];

        foreach (IPAddress ip in blockedV6)
        {
            await Assert.That(SsrfAddressClassifier.IsBlockedAddress(ip, allowLoopback: false, includeLocalInterfaces: true))
                .IsTrue();
        }

        await Assert.That(SsrfAddressClassifier.IsBlockedAddress(IPAddress.Loopback, allowLoopback: false))
            .IsTrue();
        await Assert.That(SsrfAddressClassifier.IsBlockedAddress(IPAddress.Loopback, allowLoopback: true))
            .IsFalse();
        await Assert.That(SsrfAddressClassifier.IsBlockedAddress(IPAddress.IPv6Loopback, allowLoopback: false))
            .IsTrue();
        await Assert.That(SsrfAddressClassifier.IsBlockedAddress(IPAddress.IPv6Loopback, allowLoopback: true))
            .IsFalse();
        await Assert.That(SsrfAddressClassifier.IsBlockedAddress(IPAddress.Loopback.MapToIPv6(), allowLoopback: true))
            .IsFalse();

        IPAddress publicV6 = IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946");
        await Assert.That(SsrfAddressClassifier.IsBlockedAddress(publicV6, allowLoopback: false, includeLocalInterfaces: false))
            .IsFalse();

        IPAddress? localNicIp = TryGetNonLoopbackLocalAddress();
        if (localNicIp is not null)
        {
            await Assert.That(SsrfAddressClassifier.IsBlockedAddress(localNicIp, allowLoopback: true, includeLocalInterfaces: true))
                .IsTrue();
        }
    }

    [Test]
    public async Task Proxy_Blocks_Expanded_Ssrf_Ranges_With_403()
    {
        IPAddress[] blocked =
        [
            new([100, 64, 0, 1]),
            new([100, 127, 255, 1]),
            new([192, 0, 2, 1]),
            new([198, 18, 0, 1]),
            new([198, 51, 100, 1]),
            new([203, 0, 113, 1]),
            new([224, 0, 0, 1]),
            new IPAddress([100, 64, 0, 1]).MapToIPv6(),
            IPAddress.Parse("64:ff9b::a9fe:a9fe"),
            new([0x20, 0x02, 0x0A, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01]),
            IPAddress.Parse("2001:0000::1"),
            IPAddress.Parse("2001:db8::1"),
            IPAddress.Parse("100::1"),
            IPAddress.Parse("fd00:ec2::254"),
        ];

        string[] allowlist = [.. blocked.Select(static ip => ip.ToString())];
        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy.StartAsync(allowlist).ConfigureAwait(false);
        await using (proxy.ConfigureAwait(false))
        {
            foreach (IPAddress ip in blocked)
            {
                string authority = $"{FormatUriHost(ip)}:443";
                string response = await SendRawTcpRequestAsync(
                    proxy.Port,
                    $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n").ConfigureAwait(false);
                await Assert.That(response).Contains("403 Forbidden", StringComparison.Ordinal);
            }
        }
    }

    [Test]
    public async Task Proxy_Enforces_Pinned_Destination_Ports_And_Validates_Idle_Timeout()
    {
        HashSet<int> pinned443 = [443];
        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy
            .StartAsync(["example.com"], useUnixSocket: false, unixSocketPath: null, pinned443, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);

        await using (proxy.ConfigureAwait(false))
        {
            string port80 = await SendRawTcpRequestAsync(
                proxy.Port,
                "CONNECT example.com:80 HTTP/1.1\r\nHost: example.com:80\r\n\r\n").ConfigureAwait(false);
            string port8080 = await SendRawTcpRequestAsync(
                proxy.Port,
                "CONNECT example.com:8080 HTTP/1.1\r\nHost: example.com:8080\r\n\r\n").ConfigureAwait(false);
            string plainHttp80 = await SendRawTcpRequestAsync(
                proxy.Port,
                "GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\n\r\n").ConfigureAwait(false);

            await Assert.That(port80).Contains("403 Forbidden", StringComparison.Ordinal);
            await Assert.That(port8080).Contains("403 Forbidden", StringComparison.Ordinal);
            await Assert.That(plainHttp80).Contains("403 Forbidden", StringComparison.Ordinal);
        }

        HttpConnectAllowlistProxy denyAllPorts = await HttpConnectAllowlistProxy
            .StartAsync(["example.com"], useUnixSocket: false, unixSocketPath: null, new HashSet<int>())
            .ConfigureAwait(false);

        await using (denyAllPorts.ConfigureAwait(false))
        {
            string rejected443 = await SendRawTcpRequestAsync(
                denyAllPorts.Port,
                "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n").ConfigureAwait(false);
            await Assert.That(rejected443).Contains("403 Forbidden", StringComparison.Ordinal);
        }

        await Assert.That(async () => await HttpConnectAllowlistProxy
            .StartAsync(["example.com"], useUnixSocket: false, unixSocketPath: null, pinned443, TimeSpan.Zero)
            .ConfigureAwait(false)).ThrowsExactly<ArgumentOutOfRangeException>();

        await Assert.That(async () => await HttpConnectAllowlistProxy
            .StartAsync(["example.com"], useUnixSocket: false, unixSocketPath: null, pinned443, TimeSpan.FromSeconds(-1))
            .ConfigureAwait(false)).ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Proxy_Closes_Idle_Connect_Tunnel_When_Idle_Timeout_Expires()
    {
        if (!await CanResolvePublicHostAsync("example.com").ConfigureAwait(false))
        {
            Skip.Test("Offline environment cannot resolve example.com; skipping live idle tunnel timeout test.");
            return;
        }

        HashSet<int> pinned443 = [443];
        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy
            .StartAsync(["example.com"], useUnixSocket: false, unixSocketPath: null, pinned443, TimeSpan.FromMilliseconds(200))
            .ConfigureAwait(false);

        await using (proxy.ConfigureAwait(false))
        {
            using CancellationTokenSource connectCts = new(TimeSpan.FromSeconds(5));
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, proxy.Port, connectCts.Token).ConfigureAwait(false);

            byte[] req = Encoding.ASCII.GetBytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n");
            await socket.SendAsync(req, SocketFlags.None, connectCts.Token).ConfigureAwait(false);

            byte[] buffer = new byte[1024];
            int headerRead;
            try
            {
                headerRead = await socket.ReceiveAsync(buffer, SocketFlags.None, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Skip.Test("Upstream TCP connection to example.com:443 timed out; skipping live idle tunnel timeout test.");
                return;
            }

            string header = Encoding.ASCII.GetString(buffer, 0, headerRead);
            if (header.Contains("502 Bad Gateway", StringComparison.Ordinal))
            {
                Skip.Test("Upstream TCP connection to example.com:443 unavailable; skipping live idle tunnel timeout test.");
                return;
            }

            await Assert.That(header).Contains("200 Connection Established", StringComparison.Ordinal);

            using CancellationTokenSource idleCts = new(TimeSpan.FromSeconds(5));
            int afterIdle = await socket.ReceiveAsync(buffer, SocketFlags.None, idleCts.Token).ConfigureAwait(false);
            await Assert.That(afterIdle).IsEqualTo(0);
        }
    }

    [Test]
    public async Task McpGateway_SafeHttpHandler_Blocks_All_Ssrf_Ranges_And_Honors_AllowLoopback()
    {
        IPAddress[] blockedDefault =
        [
            new([127, 0, 0, 1]),
            new([10, 0, 0, 1]),
            new([100, 64, 0, 1]),
            new([169, 254, 169, 254]),
            new([192, 168, 1, 1]),
            IPAddress.Parse("fd00:ec2::254"),
            IPAddress.Parse("64:ff9b::a9fe:a9fe"),
            new([0x20, 0x02, 0x0A, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01]),
        ];

        using SocketsHttpHandler denyHandler = McpGateway.CreateSafeHttpHandler(new McpGatewayOptions { AllowLoopbackUpstreams = false });
        using HttpClient denyClient = new(denyHandler) { Timeout = TimeSpan.FromSeconds(5) };

        foreach (IPAddress ip in blockedDefault)
        {
            Uri target = new($"http://{FormatUriHost(ip)}:80/");
            HttpRequestException? ex = await Assert.That(async () => await denyClient.GetAsync(target).ConfigureAwait(false))
                .ThrowsExactly<HttpRequestException>();
            await Assert.That(ex).IsNotNull();
            await Assert.That(ex!.Message).Contains("disallowed IP address", StringComparison.Ordinal);
        }

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serverTask = ServeSingleOkResponseAsync(listener);

        using SocketsHttpHandler allowLoopbackHandler = McpGateway.CreateSafeHttpHandler(new McpGatewayOptions { AllowLoopbackUpstreams = true });
        using HttpClient allowLoopbackClient = new(allowLoopbackHandler) { Timeout = TimeSpan.FromSeconds(5) };

        using HttpResponseMessage okResp = await allowLoopbackClient.GetAsync(new Uri($"http://{IPAddress.Loopback}:{port}/")).ConfigureAwait(false);
        await serverTask.ConfigureAwait(false);
        await Assert.That(okResp.StatusCode).IsEqualTo(HttpStatusCode.OK);

        IPAddress cgnat = new([100, 64, 0, 1]);
        HttpRequestException? cgnatEx = await Assert.That(async () => await allowLoopbackClient.GetAsync(new Uri($"http://{cgnat}:80/")).ConfigureAwait(false))
            .ThrowsExactly<HttpRequestException>();
        await Assert.That(cgnatEx).IsNotNull();
        await Assert.That(cgnatEx!.Message).Contains("disallowed IP address", StringComparison.Ordinal);
    }

    [Test]
    public async Task CompiledToolPermissionPolicy_Blocks_Dns_Resolved_Ssrf_Mixed_Records_And_Failures()
    {
        string workspace = CreateWorkspace();
        try
        {
            IPAddress publicIp = new([93, 184, 216, 34]);
            IPAddress[] blockedResolved =
            [
                new([10, 0, 0, 1]),
                new([100, 64, 0, 1]),
                new([169, 254, 169, 254]),
                new([192, 168, 1, 1]),
                IPAddress.Loopback,
                IPAddress.Parse("64:ff9b::a9fe:a9fe"),
                IPAddress.Parse("fd00:ec2::254"),
            ];

            foreach (IPAddress blockedIp in blockedResolved)
            {
                CompiledToolPermissionPolicy policy = CreateWebFetchPolicy(
                    workspace,
                    (_, _) => Task.FromResult<IPAddress[]>([publicIp, blockedIp]));

                ToolPermissionDecision decision = await policy
                    .EvaluateAsync(new ToolPermissionRequest("r1", "WebFetch", CanonicalToolKind.WebFetch, BuildJsonObject("url", "https://rebind.example/data")))
                    .ConfigureAwait(false);
                await Assert.That(decision.Allowed).IsFalse();
            }

            CompiledToolPermissionPolicy emptyDns = CreateWebFetchPolicy(workspace, (_, _) => Task.FromResult<IPAddress[]>([]));
            await Assert.That((await emptyDns.ValidateWebFetchUrlAsync("https://empty.example/").ConfigureAwait(false)).Allowed).IsFalse();

            CompiledToolPermissionPolicy throwingDns = CreateWebFetchPolicy(workspace, (_, _) => throw new SocketException());
            await Assert.That((await throwingDns.ValidateWebFetchUrlAsync("https://fail.example/").ConfigureAwait(false)).Allowed).IsFalse();

            int dnsCalls = 0;
            CompiledToolPermissionPolicy literalPolicy = CreateWebFetchPolicy(workspace, (_, _) =>
            {
                Interlocked.Increment(ref dnsCalls);
                return Task.FromResult<IPAddress[]>([publicIp]);
            });
            ToolPermissionDecision cgnatLiteral = await literalPolicy
                .ValidateWebFetchUrlAsync($"http://{new IPAddress([100, 64, 0, 1])}/")
                .ConfigureAwait(false);
            await Assert.That(cgnatLiteral.Allowed).IsFalse();
            await Assert.That(dnsCalls).IsEqualTo(0);

            ToolPermissionDecision allowed = await literalPolicy
                .ValidateWebFetchUrlAsync("https://public.example/docs")
                .ConfigureAwait(false);
            await Assert.That(allowed.Allowed).IsTrue();
            await Assert.That(dnsCalls).IsEqualTo(1);
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task CompiledToolPermissionPolicy_Blocks_Container_Runtime_Sockets_Unless_Allowed()
    {
        string workspace = CreateWorkspace();
        try
        {
            string localDockerSock = Path.Combine(workspace, "docker.sock");
            await File.WriteAllTextAsync(localDockerSock, string.Empty).ConfigureAwait(false);

            string symlinkPath = Path.Combine(workspace, "sock-link");
            File.CreateSymbolicLink(symlinkPath, localDockerSock);

            await VerifyDeniedAndAllowedContainerSocketsAsync(workspace, symlinkPath).ConfigureAwait(false);
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    private static async Task VerifyDeniedAndAllowedContainerSocketsAsync(string workspace, string symlinkPath)
    {
        CompiledToolPermissionPolicy deniedPolicy = new(
            new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite, ToolCapability.ShellExec] },
            workspace,
            compiler: null,
            provider: null,
            dnsResolver: null,
            allowContainerRuntimeSockets: false);

        string[] blockedFilePaths =
        [
            "docker.sock",
            "podman.sock",
            "containerd.sock",
            "/var/run/docker.sock",
            "/run/podman/podman.sock",
            "/run/containerd/containerd.sock",
            symlinkPath,
        ];

        await AssertSocketPolicyDecisionsAsync(deniedPolicy, blockedFilePaths, expectedAllowed: false).ConfigureAwait(false);

        CompiledToolPermissionPolicy allowedPolicy = new(
            new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.ShellExec] },
            workspace,
            compiler: null,
            provider: null,
            dnsResolver: null,
            allowContainerRuntimeSockets: true);

        await Assert.That((await allowedPolicy
            .EvaluateAsync(new ToolPermissionRequest("r4", "Read", CanonicalToolKind.FileRead, BuildJsonObject("path", "docker.sock")))
            .ConfigureAwait(false)).Allowed).IsTrue();
        await Assert.That((await allowedPolicy
            .EvaluateAsync(new ToolPermissionRequest("r5", "Bash", CanonicalToolKind.ShellExec, BuildJsonObject("command", "stat docker.sock")))
            .ConfigureAwait(false)).Allowed).IsTrue();
    }

    private static async Task AssertSocketPolicyDecisionsAsync(
        CompiledToolPermissionPolicy policy,
        string[] blockedFilePaths,
        bool expectedAllowed)
    {
        foreach (string path in blockedFilePaths)
        {
            ToolPermissionDecision decision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Read", CanonicalToolKind.FileRead, BuildJsonObject("path", path)))
                .ConfigureAwait(false);
            await Assert.That(decision.Allowed).IsEqualTo(expectedAllowed);
        }

        string[] blockedCommands =
        [
            "ls /var/run/docker.sock",
            "curl --unix-socket /run/podman/podman.sock http://d/info",
            "ctr --address /run/containerd/containerd.sock ls",
            "DOCKER_HOST=unix:///var/run/docker.sock docker ps",
            "stat docker.sock",
        ];

        foreach (string cmd in blockedCommands)
        {
            ToolPermissionDecision decision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Bash", CanonicalToolKind.ShellExec, BuildJsonObject("command", cmd)))
                .ConfigureAwait(false);
            await Assert.That(decision.Allowed).IsEqualTo(expectedAllowed);
        }

        ToolPermissionDecision safeCommand = await policy
            .EvaluateAsync(new ToolPermissionRequest("r3", "Bash", CanonicalToolKind.ShellExec, BuildJsonObject("command", "echo hello")))
            .ConfigureAwait(false);
        await Assert.That(safeCommand.Allowed).IsTrue();
    }

    [Test]
    public async Task SecretRedactor_Redacts_Auth_Schemes_Headers_UserInfo_And_Query_Params_Idempotently()
    {
        string basicB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:s3cr3t-pw"));
        string syntheticApiKey = string.Concat("ak_live", "_987654");
        string input = string.Join(
            '\n',
            $"Basic {basicB64}",
            $"Authorization: Basic {basicB64}",
            "Token tok_abc123456",
            "Authorization: Token tok_header_val",
            "Authorization: Bearer jwt.payload.sig",
            $"ApiKey: {syntheticApiKey}",
            "Api-Key: ak_dash_123456",
            "X-Api-Key: xak_secret_val",
            "X-Auth-Token: xat_secret_val",
            $"Proxy-Authorization: Basic {basicB64}",
            "Proxy-Authorization: Bearer proxy_jwt_secret",
            "{\"X-Api-Key\": \"json_secret_val\"}",
            "https://deploy:topsecret@git.example.com/repo.git",
            "https://pat_only_user@github.com/org/repo.git",
            "https://api.example.com/v1?access_token=at_111&api_key=ak_222&token=tk_333&client_secret=cs_444&password=pw_555&key=ky_666&sig=sg_777&X-Amz-Signature=amz_888#frag",
            "https://s3.example.com/obj?x-amz-signature=low_999&safe=ok");

        string scrubbed = SecretRedactor.Redact(input);
        string[] forbidden =
        [
            basicB64, "tok_abc123456", "tok_header_val", "jwt.payload.sig",
            "ak_live_987654", "ak_dash_123456", "xak_secret_val", "xat_secret_val",
            "proxy_jwt_secret", "json_secret_val", "deploy:topsecret", "pat_only_user",
            "at_111", "ak_222", "tk_333", "cs_444", "pw_555", "ky_666", "sg_777",
            "amz_888", "low_999",
        ];

        foreach (string secret in forbidden)
        {
            await Assert.That(scrubbed).DoesNotContain(secret, StringComparison.Ordinal);
        }

        await Assert.That(scrubbed).Contains("safe=ok", StringComparison.Ordinal);
        await Assert.That(scrubbed).Contains("#frag", StringComparison.Ordinal);
        await Assert.That(scrubbed).Contains("Authorization: Bearer [REDACTED]", StringComparison.Ordinal);
        await Assert.That(scrubbed).Contains("Proxy-Authorization: [REDACTED]", StringComparison.Ordinal);
        await Assert.That(scrubbed).Contains("https://[REDACTED]@github.com/org/repo.git", StringComparison.Ordinal);
        await Assert.That(SecretRedactor.Redact(scrubbed)).IsEqualTo(scrubbed);
    }

    [Test]
    public async Task SecretRedactor_Preserves_NonSecret_Prose_And_Benign_Query_Params()
    {
        const string benign =
            "Basic authentication failed; Invalid token in request; Token limit exceeded; "
            + "https://example.com/@handle/post?page_token=cursor1&monkey=banana&design=blue";

        await Assert.That(SecretRedactor.Redact(benign)).IsEqualTo(benign);
    }

    private static CompiledToolPermissionPolicy CreateWebFetchPolicy(
        string workspace,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver) =>
        new(
            new ToolPolicySpec { Allowed = [ToolCapability.WebFetch] },
            workspace,
            compiler: null,
            provider: null,
            dnsResolver: resolver);

    private static async Task<string> SendRawTcpRequestAsync(int port, string rawRequest)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
        await socket.SendAsync(Encoding.ASCII.GetBytes(rawRequest), SocketFlags.None, cts.Token).ConfigureAwait(false);

        byte[] buffer = new byte[4096];
        int read = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static async Task ServeSingleOkResponseAsync(TcpListener listener)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
        using NetworkStream stream = client.GetStream();
        byte[] reqBuffer = new byte[1024];
        _ = await stream.ReadAsync(reqBuffer).ConfigureAwait(false);
        byte[] resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        await stream.WriteAsync(resp).ConfigureAwait(false);
    }

    private static async Task<bool> CanResolvePublicHostAsync(string host)
    {
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            return addresses.Length > 0
                && !SsrfAddressClassifier.IsBlockedAddress(addresses[0], allowLoopback: false, includeLocalInterfaces: true);
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static IPAddress? TryGetNonLoopbackLocalAddress()
    {
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (!IPAddress.IsLoopback(unicast.Address))
                    {
                        return unicast.Address;
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        return null;
    }

    private static string FormatUriHost(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();

    private static string BuildJsonObject(string key, string value)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString(key, value);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string CreateWorkspace()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteSafe(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
