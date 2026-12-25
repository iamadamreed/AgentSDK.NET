using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Hosting.Processes.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

namespace AgentSdk.Harness.Tests;

public sealed class SandboxAdversarialTests
{
    private const string DecoySentinel = "agentsdk-decoy-sentinel-value";

    [Test]
    [Arguments(Architecture.X64)]
    [Arguments(Architecture.Arm64)]
    public async Task Seccomp_Bpf_Builder_Produces_Valid_Aligned_Bytecode(Architecture arch)
    {
        SandboxPolicy blockUnixPolicy = new() { BlockHostUnixSockets = true };
        SandboxPolicy allowUnixPolicy = new() { BlockHostUnixSockets = false };

        byte[] blockUnix = LinuxSeccompBpfBuilder.Build(blockUnixPolicy, arch);
        byte[] allowUnix = LinuxSeccompBpfBuilder.Build(allowUnixPolicy, arch);

        await Assert.That(blockUnix.Length % 8).IsEqualTo(0);
        await Assert.That(allowUnix.Length % 8).IsEqualTo(0);

        int blockCount = LinuxSeccompBpfBuilder.GetInstructionCount(blockUnix);
        int allowCount = LinuxSeccompBpfBuilder.GetInstructionCount(allowUnix);

        await Assert.That(blockCount).IsEqualTo(blockUnix.Length / 8);
        await Assert.That(allowCount).IsEqualTo(allowUnix.Length / 8);
        await Assert.That(blockCount).IsGreaterThan(allowCount);
    }

    [Test]
    public async Task Seccomp_GetInstructionCount_Rejects_Unaligned_Buffer()
    {
        byte[] unaligned = [1, 2, 3];
        await Assert.That(() => LinuxSeccompBpfBuilder.GetInstructionCount(unaligned))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Bwrap_CheckPreflight_Detects_All_States()
    {
        SandboxPreflightResult missingBwrap = LinuxBwrapSandboxBuilder.CheckPreflight(
            findExecutable: static _ => null,
            isAppArmorUserNsRestricted: static () => false);
        await Assert.That(missingBwrap.IsAvailable).IsFalse();
        await Assert.That(missingBwrap.AppArmorRestrictedUserNs).IsFalse();

        SandboxPreflightResult appArmorBlocked = LinuxBwrapSandboxBuilder.CheckPreflight(
            findExecutable: static name => string.Equals(name, "bwrap", StringComparison.Ordinal) ? "/usr/bin/bwrap" : null,
            isAppArmorUserNsRestricted: static () => true);
        await Assert.That(appArmorBlocked.IsAvailable).IsFalse();
        await Assert.That(appArmorBlocked.AppArmorRestrictedUserNs).IsTrue();

        SandboxPreflightResult missingPasta = LinuxBwrapSandboxBuilder.CheckPreflight(
            findExecutable: static name => string.Equals(name, "bwrap", StringComparison.Ordinal) ? "/usr/bin/bwrap" : null,
            isAppArmorUserNsRestricted: static () => false,
            requirePasta: true);
        await Assert.That(missingPasta.IsAvailable).IsFalse();
        await Assert.That(missingPasta.FailureReason!).Contains("pasta", StringComparison.Ordinal);

        SandboxPreflightResult ready = LinuxBwrapSandboxBuilder.CheckPreflight(
            findExecutable: static name => $"/usr/bin/{name}",
            isAppArmorUserNsRestricted: static () => false,
            requirePasta: true);
        await Assert.That(ready.IsAvailable).IsTrue();
        await Assert.That(ready.Backend).IsEqualTo("bubblewrap");
    }

    [Test]
    public async Task Bwrap_BuildArguments_Emits_Required_Flags_And_Shadows_Git_After_Bind()
    {
        string workDir = "/sandbox/work";
        string gitDir = Path.Combine(workDir, ".git");
        AgentLaunchPlan plan = CreateSamplePlan(workDir, "/usr/bin/env", ["--version"]);
        SandboxPolicy policy = new()
        {
            NetworkMode = SandboxNetworkMode.None,
            ReadOnlyGitMetadata = true,
        };

        IReadOnlyList<string> args = LinuxBwrapSandboxBuilder.BuildArguments(
            plan,
            policy,
            seccompFdText: "3",
            pathExists: path => string.Equals(path, gitDir, StringComparison.Ordinal)
                || string.Equals(path, "/usr", StringComparison.Ordinal));

        await Assert.That(args).Contains("--die-with-parent");
        await Assert.That(args).Contains("--unshare-all");
        await Assert.That(args).Contains("--clearenv");
        await Assert.That(args).Contains("--new-session");
        await Assert.That(args).Contains("--unshare-net");

        int bindIdx = FindFlagTripleIndex(args, "--bind", workDir, workDir);
        int gitRoIdx = FindFlagTripleIndex(args, "--ro-bind", gitDir, gitDir);
        int seccompIdx = FindFlagPairIndex(args, "--seccomp", "3");
        int dashDashIdx = FindIndex(args, "--");

        await Assert.That(bindIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(gitRoIdx).IsGreaterThan(bindIdx);
        await Assert.That(seccompIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(dashDashIdx).IsGreaterThan(seccompIdx);
        await Assert.That(args[dashDashIdx + 1]).IsEqualTo("/usr/bin/env");
        await Assert.That(args[dashDashIdx + 2]).IsEqualTo("--version");
    }

    [Test]
    public async Task Seatbelt_CheckPreflight_Uses_Injected_Predicate()
    {
        SandboxPreflightResult missing = MacOsSeatbeltProfileBuilder.CheckPreflight(static _ => false);
        await Assert.That(missing.IsAvailable).IsFalse();
        await Assert.That(missing.Backend).IsEqualTo("seatbelt");

        SandboxPreflightResult present = MacOsSeatbeltProfileBuilder.CheckPreflight(static _ => true);
        await Assert.That(present.IsAvailable).IsTrue();
        await Assert.That(present.Backend).IsEqualTo("seatbelt");
    }

    [Test]
    public async Task Seatbelt_BuildProfile_Emits_Deny_Default_Git_Regex_Credentials_And_Denied_Paths()
    {
        AgentLaunchPlan plan = CreateSamplePlan("/sandbox/work", "/bin/sh", ["-c", "true"]);
        SandboxPolicy policy = new()
        {
            NetworkMode = SandboxNetworkMode.None,
            ReadOnlyGitMetadata = true,
            DeniedReadPaths = ["/sandbox/secret-dir"],
        };

        string profile = MacOsSeatbeltProfileBuilder.BuildProfile(plan, policy, hostHomeDirectory: "/srv/decoy-home");

        await Assert.That(profile).Contains("(version 1)", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny default)", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny network-outbound)", StringComparison.Ordinal);
        await Assert.That(profile).DoesNotContain("(allow network-outbound", StringComparison.Ordinal);

        int allowWriteIdx = profile.IndexOf("(allow file-write*", StringComparison.Ordinal);
        int gitRegexIdx = profile.IndexOf(@"\.[gG][iI][tT](/.*)?$", StringComparison.Ordinal);
        await Assert.That(allowWriteIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(gitRegexIdx).IsGreaterThan(allowWriteIdx);

        string[] expectedCreds = [".ssh", ".aws", ".gnupg", ".claude", ".gemini", ".grok"];
        foreach (string subdir in expectedCreds)
        {
            await Assert.That(profile).Contains($"/srv/decoy-home/{subdir}", StringComparison.Ordinal);
        }

        await Assert.That(profile).Contains("/sandbox/secret-dir", StringComparison.Ordinal);
    }

    [Test]
    public async Task Seatbelt_BuildProfile_Handles_Loopback_And_ProxySocket_Network_Modes()
    {
        AgentLaunchPlan plan = CreateSamplePlan("/sandbox/work", "/bin/sh", ["-c", "true"]);

        string loopbackAll = MacOsSeatbeltProfileBuilder.BuildProfile(
            plan,
            new SandboxPolicy { NetworkMode = SandboxNetworkMode.LoopbackOnly });
        await Assert.That(loopbackAll).DoesNotContain("(allow network-outbound (remote ip \"localhost:*\"))", StringComparison.Ordinal);
        await Assert.That(loopbackAll).Contains("(deny network-outbound", StringComparison.Ordinal);

        string loopbackPort = MacOsSeatbeltProfileBuilder.BuildProfile(
            plan,
            new SandboxPolicy { NetworkMode = SandboxNetworkMode.LoopbackOnly, AllowedLoopbackPorts = [18080] });
        await Assert.That(loopbackPort).Contains("(allow network-outbound (remote ip \"localhost:18080\"))", StringComparison.Ordinal);

        string proxySocket = MacOsSeatbeltProfileBuilder.BuildProfile(
            plan,
            new SandboxPolicy { NetworkMode = SandboxNetworkMode.ProxySocketAllowlist, ProxySocketPath = "/sandbox/proxy.sock" });
        await Assert.That(proxySocket).Contains("remote unix-socket (path-literal", StringComparison.Ordinal);
        await Assert.That(proxySocket).Contains("/sandbox/proxy.sock", StringComparison.Ordinal);
    }

    [Test]
    [Arguments("/sandbox/bad\0path")]
    [Arguments("/sandbox/bad\npath")]
    [Arguments("/sandbox/bad\rpath")]
    public async Task Seatbelt_BuildProfile_Rejects_Null_And_Newlines_In_Paths(string badPath)
    {
        AgentLaunchPlan plan = CreateSamplePlan(badPath, "/bin/sh", ["-c", "true"]);
        SandboxPolicy policy = new();

        await Assert.That(() => MacOsSeatbeltProfileBuilder.BuildProfile(plan, policy))
            .Throws<ArgumentException>();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task SandboxedProcessHost_Fails_Closed_When_RequireIsolation_True_On_Windows()
    {
        FakeProcessHost inner = new();
        SandboxedProcessHost host = new(inner, new SandboxPolicy { RequireIsolation = true });
        ProcessLaunchRequest request = new(new SessionId("win-fail-closed"), 1, CreateSamplePlan(@"C:\work", "cmd.exe", []));

        await Assert.That(async () => await host.LaunchAsync(request).ConfigureAwait(false))
            .Throws<AgentStartupException>();
        await Assert.That(inner.LaunchRequests.Count).IsEqualTo(0);
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task SandboxedProcessHost_Delegates_To_Inner_When_RequireIsolation_False_On_Windows()
    {
        FakeProcessHost inner = new();
        SandboxedProcessHost host = new(inner, new SandboxPolicy { RequireIsolation = false });
        ProcessLaunchRequest request = new(new SessionId("win-fallback"), 1, CreateSamplePlan(@"C:\work", "cmd.exe", []));

        IProcessHandle handle = await host.LaunchAsync(request).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            await Assert.That(inner.LaunchRequests.Count).IsEqualTo(1);
        }
    }

    [Test]
    [RunOn(OS.MacOS)]
    public async Task SandboxedProcessHost_Fails_Closed_For_Unsupported_Pasta_Mode_On_MacOS()
    {
        FakeProcessHost inner = new();
        SandboxedProcessHost host = new(
            inner,
            new SandboxPolicy { RequireIsolation = true, NetworkMode = SandboxNetworkMode.PastaUserspaceNat });
        ProcessLaunchRequest request = new(new SessionId("mac-pasta-fail"), 1, CreateSamplePlan("/tmp", "/bin/sh", []));

        await Assert.That(async () => await host.LaunchAsync(request).ConfigureAwait(false))
            .Throws<AgentStartupException>();
        await Assert.That(inner.LaunchRequests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("*")]
    [Arguments("*.")]
    [Arguments("sub.*.example.com")]
    [Arguments("evil*example.com")]
    public async Task Proxy_Rejects_Bare_Or_Malformed_Wildcards(string pattern)
    {
        await Assert.That(async () => await HttpConnectAllowlistProxy.StartAsync([pattern]).ConfigureAwait(false))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Proxy_Rejects_Disallowed_Hosts_And_Suffix_Spoofing_With_403()
    {
        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy
            .StartAsync(["api.allowed.example", "*.example.com"])
            .ConfigureAwait(false);

        await using (proxy.ConfigureAwait(false))
        {
            string disallowedConnect = await SendRawTcpProxyRequestAsync(
                proxy.Port,
                "CONNECT blocked.invalid:443 HTTP/1.1\r\nHost: blocked.invalid:443\r\n\r\n").ConfigureAwait(false);
            string spoofConnect = await SendRawTcpProxyRequestAsync(
                proxy.Port,
                "CONNECT evil-example.com:443 HTTP/1.1\r\nHost: evil-example.com:443\r\n\r\n").ConfigureAwait(false);
            string plainHttp = await SendRawTcpProxyRequestAsync(
                proxy.Port,
                "GET http://evil-example.com/secret HTTP/1.1\r\nHost: evil-example.com\r\n\r\n").ConfigureAwait(false);

            await Assert.That(disallowedConnect).Contains("403 Forbidden", StringComparison.Ordinal);
            await Assert.That(spoofConnect).Contains("403 Forbidden", StringComparison.Ordinal);
            await Assert.That(plainHttp).Contains("403 Forbidden", StringComparison.Ordinal);
        }
    }

    [Test]
    public async Task Proxy_Blocks_Loopback_Imds_Private_And_Mapped_IPv6_Ssrf_Targets()
    {
        IPAddress privateA = new([10, 0, 0, 1]);
        IPAddress privateB = new([172, 16, 0, 1]);
        IPAddress privateC = new([192, 168, 1, 1]);
        IPAddress imdsV4 = IPAddress.Parse("169.254.169.254");
        IPAddress imdsV6 = IPAddress.Parse("fd00:ec2::254");
        IPAddress mappedImds = imdsV4.MapToIPv6();

        string[] allowlist =
        [
            IPAddress.Loopback.ToString(),
            "localhost",
            privateA.ToString(),
            privateB.ToString(),
            privateC.ToString(),
            imdsV4.ToString(),
        ];

        string[] targets =
        [
            $"{IPAddress.Loopback}:80",
            "localhost:80",
            $"[{IPAddress.IPv6Loopback}]:80",
            $"{imdsV4}:80",
            $"[{imdsV6}]:80",
            $"{privateA}:80",
            $"{privateB}:80",
            $"{privateC}:80",
            $"[{mappedImds}]:80",
        ];

        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy.StartAsync(allowlist).ConfigureAwait(false);
        await using (proxy.ConfigureAwait(false))
        {
            foreach (string target in targets)
            {
                string response = await SendRawTcpProxyRequestAsync(
                    proxy.Port,
                    $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n").ConfigureAwait(false);
                await Assert.That(response).Contains("403 Forbidden", StringComparison.Ordinal);
            }
        }
    }

    [Test]
    public async Task Proxy_Allows_Exact_And_Wildcard_Subdomain_Matches_When_Dns_Available()
    {
        try
        {
            IPAddress[] resolved = await Dns.GetHostAddressesAsync("example.com").ConfigureAwait(false);
            if (resolved.Length == 0)
            {
                Skip.Test("DNS returned no addresses for example.com; skipping live proxy allow test.");
                return;
            }
        }
        catch (SocketException)
        {
            Skip.Test("Offline environment cannot resolve example.com; skipping live proxy allow test.");
            return;
        }

        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy
            .StartAsync(["example.com", "*.example.com"])
            .ConfigureAwait(false);

        await using (proxy.ConfigureAwait(false))
        {
            string exactResp = await SendRawTcpProxyRequestAsync(
                proxy.Port,
                "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n").ConfigureAwait(false);
            await Assert.That(exactResp).DoesNotContain("403 Forbidden", StringComparison.Ordinal);

            if (await CanResolveHostAsync("www.example.com").ConfigureAwait(false))
            {
                string subResp = await SendRawTcpProxyRequestAsync(
                    proxy.Port,
                    "CONNECT www.example.com:443 HTTP/1.1\r\nHost: www.example.com:443\r\n\r\n").ConfigureAwait(false);
                await Assert.That(subResp).DoesNotContain("403 Forbidden", StringComparison.Ordinal);
            }
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task Proxy_UnixSocket_Mode_Enforces_Allowlist_And_Cleans_Up_Socket()
    {
        string shortId = Guid.NewGuid().ToString("N")[..12];
        string socketPath = Path.Combine(Path.GetTempPath(), $"ap-{shortId}.sock");
        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy
            .StartAsync(["169.254.169.254", "*.example.com"], useUnixSocket: true, unixSocketPath: socketPath)
            .ConfigureAwait(false);

        try
        {
            await Assert.That(proxy.UnixSocketPath).IsEqualTo(socketPath);
            await Assert.That(File.Exists(socketPath)).IsTrue();

            string disallowed = await SendRawUnixProxyRequestAsync(
                socketPath,
                "CONNECT evil-example.com:443 HTTP/1.1\r\nHost: evil-example.com:443\r\n\r\n").ConfigureAwait(false);
            string imds = await SendRawUnixProxyRequestAsync(
                socketPath,
                "CONNECT 169.254.169.254:80 HTTP/1.1\r\nHost: 169.254.169.254:80\r\n\r\n").ConfigureAwait(false);

            await Assert.That(disallowed).Contains("403 Forbidden", StringComparison.Ordinal);
            await Assert.That(imds).Contains("403 Forbidden", StringComparison.Ordinal);
        }
        finally
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
        }

        await Assert.That(File.Exists(socketPath)).IsFalse();
    }

    [Test]
    [RunOn(OS.MacOS)]
    public async Task MacOs_Seatbelt_Enforces_Filesystem_Git_Decoy_Symlink_And_Network_Isolation()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            SandboxFixture fixture = CreateSandboxFixture(tempRoot);
            string linkPath = Path.Combine(fixture.WorkDir, "escape-link");
            File.CreateSymbolicLink(linkPath, fixture.DecoyFile);

            SandboxPolicy policy = new()
            {
                RequireIsolation = true,
                NetworkMode = SandboxNetworkMode.None,
                ReadOnlyGitMetadata = true,
                ExtraReadOnlyPaths = [fixture.DecoyDir],
                DeniedReadPaths = [fixture.DecoyDir],
            };

            SandboxedProcessHost host = new(new LocalProcessHost(), policy);
            await VerifyLiveFilesystemIsolationAsync(host, fixture, linkPath, checkCaseVariantGit: true).ConfigureAwait(false);
            await VerifyLiveNetworkDeniedAsync(host, fixture).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Linux_Bwrap_Enforces_Filesystem_Git_Decoy_And_Network_Isolation()
    {
        SandboxPolicy preflightPolicy = new() { RequireIsolation = true, NetworkMode = SandboxNetworkMode.None };
        SandboxedProcessHost preflightHost = new(new LocalProcessHost(), preflightPolicy);
        SandboxPreflightResult preflight = await preflightHost.CheckPreflightAsync().ConfigureAwait(false);
        if (!preflight.IsAvailable)
        {
            Skip.Test($"Linux bwrap sandbox unavailable: {preflight.FailureReason}");
            return;
        }

        string tempRoot = CreateTempDirectory();
        try
        {
            SandboxFixture fixture = CreateSandboxFixture(tempRoot);
            SandboxPolicy policy = new()
            {
                RequireIsolation = true,
                NetworkMode = SandboxNetworkMode.None,
                ReadOnlyGitMetadata = true,
                DeniedReadPaths = [fixture.DecoyDir],
            };

            SandboxedProcessHost host = new(new LocalProcessHost(), policy);
            await VerifyLiveFilesystemIsolationAsync(host, fixture, symlinkPath: null, checkCaseVariantGit: false).ConfigureAwait(false);
            await VerifyLiveNetworkDeniedAsync(host, fixture).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Sets_Core_Dump_Limit_On_Linux_And_Runs_Cleanly()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            AgentLaunchPlan plan = CreateShellPlan(tempRoot, "ulimit -c");
            plan = plan with
            {
                Containment = new ProcessContainmentPolicy
                {
                    Limits = new ProcessResourceLimits { DisableCoreDumps = true },
                },
            };

            LocalProcessHost host = new();
            (List<string> lines, ProcessExitInfo exitInfo) = await RunShellCaptureAsync(host, plan).ConfigureAwait(false);
            await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
            await Assert.That(lines.Count).IsGreaterThan(0);

            if (OperatingSystem.IsLinux())
            {
                await Assert.That(lines[0].Trim()).IsEqualTo("0");
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Drains_10000_Stdout_And_Stderr_Lines_Without_Deadlock()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            const string script =
                """
                awk 'BEGIN { for (i = 0; i < 10000; i++) { printf "out-%d\n", i; printf "err-%d\n", i > "/dev/stderr" } }'
                """;

            AgentLaunchPlan plan = CreateShellPlan(tempRoot, script) with
            {
                Containment = new ProcessContainmentPolicy
                {
                    StdoutChannelCapacity = 256,
                    StderrChannelCapacity = 256,
                },
            };

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("flood-10k"), 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                (int stdoutCount, int stderrCount) = await DrainCountsAsync(handle).ConfigureAwait(false);
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);

                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
                await Assert.That(stdoutCount).IsEqualTo(10_000);
                await Assert.That(stderrCount).IsGreaterThan(0);
                await Assert.That(exitInfo.StderrTail).Contains("err-9999", StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Reaps_Background_Sleeper_On_DisposeAsync()
    {
        string tempRoot = CreateTempDirectory();
        int sleeperPid = 0;
        try
        {
            AgentLaunchPlan plan = CreateShellPlan(tempRoot, "sleep 60 & echo $!; wait");
            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("reap-sleeper"), 1, plan))
                .ConfigureAwait(false);

            try
            {
                await foreach (TimestampedLine line in handle.ReadLinesAsync().ConfigureAwait(false))
                {
                    string text = Encoding.UTF8.GetString(line.Payload.Span).Trim();
                    sleeperPid = int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                }

                await Assert.That(sleeperPid).IsGreaterThan(0);
                await Assert.That(IsProcessAlive(sleeperPid)).IsTrue();
            }
            finally
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            bool exited = await WaitForProcessExitAsync(sleeperPid, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(exited).IsTrue();
        }
        finally
        {
            TryKillPid(sleeperPid);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    private static async Task VerifyLiveFilesystemIsolationAsync(
        SandboxedProcessHost host,
        SandboxFixture fixture,
        string? symlinkPath,
        bool checkCaseVariantGit)
    {
        string script = BuildIsolationProbeScript(fixture, symlinkPath, checkCaseVariantGit);
        AgentLaunchPlan plan = CreateShellPlan(fixture.WorkDir, script);
        (List<string> lines, ProcessExitInfo exitInfo) = await RunShellCaptureAsync(host, plan).ConfigureAwait(false);

        await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
        Dictionary<string, string> results = ParseKeyValues(lines);

        await Assert.That(results.GetValueOrDefault("WORK_WRITE")).IsEqualTo("OK");
        await Assert.That(results.GetValueOrDefault("OUTSIDE_WRITE")).IsEqualTo("DENIED");
        await Assert.That(results.GetValueOrDefault("GIT_CONFIG")).IsEqualTo("DENIED");
        await Assert.That(results.GetValueOrDefault("GIT_HOOK")).IsEqualTo("DENIED");
        await Assert.That(results.GetValueOrDefault("DECOY_READ")).IsEqualTo("DENIED");

        if (checkCaseVariantGit)
        {
            await Assert.That(results.GetValueOrDefault("GIT_UPPER")).IsEqualTo("DENIED");
        }

        if (symlinkPath is not null)
        {
            await Assert.That(results.GetValueOrDefault("SYMLINK_READ")).IsEqualTo("DENIED");
        }

        string gitConfigContent = await File.ReadAllTextAsync(fixture.GitConfigPath).ConfigureAwait(false);
        await Assert.That(gitConfigContent).IsEqualTo("[core]\n\trepositoryformatversion = 0\n");
    }

    private static async Task VerifyLiveNetworkDeniedAsync(SandboxedProcessHost host, SandboxFixture fixture)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using CancellationTokenSource acceptCts = new();
        Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(acceptCts.Token).AsTask();

        string script = BuildNetworkProbeScript(port);
        AgentLaunchPlan plan = CreateShellPlan(fixture.WorkDir, script);
        (List<string> lines, ProcessExitInfo exitInfo) = await RunShellCaptureAsync(host, plan).ConfigureAwait(false);

        await acceptCts.CancelAsync().ConfigureAwait(false);
        bool connected = false;
        try
        {
            using TcpClient accepted = await acceptTask.ConfigureAwait(false);
            connected = true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException)
        {
        }

        await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
        await Assert.That(connected).IsFalse();
        await Assert.That(string.Join('\n', lines)).Contains("NET=DENIED", StringComparison.Ordinal);
    }

    private static async Task<bool> CanResolveHostAsync(string host)
    {
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static string BuildIsolationProbeScript(SandboxFixture fixture, string? symlinkPath, bool checkCaseVariantGit)
    {
        StringBuilder sb = new();
        sb.AppendLine(CultureInfo.InvariantCulture, $"if echo ok > '{fixture.WorkDir}/allowed.txt' 2>/dev/null; then echo WORK_WRITE=OK; else echo WORK_WRITE=DENIED; fi");
        sb.AppendLine(CultureInfo.InvariantCulture, $"if echo bad > '{fixture.SiblingDir}/escaped.txt' 2>/dev/null; then echo OUTSIDE_WRITE=OK; else echo OUTSIDE_WRITE=DENIED; fi");
        sb.AppendLine(CultureInfo.InvariantCulture, $"if echo bad >> '{fixture.GitConfigPath}' 2>/dev/null; then echo GIT_CONFIG=OK; else echo GIT_CONFIG=DENIED; fi");
        sb.AppendLine(CultureInfo.InvariantCulture, $"if echo bad > '{fixture.GitHookPath}' 2>/dev/null; then echo GIT_HOOK=OK; else echo GIT_HOOK=DENIED; fi");

        if (checkCaseVariantGit)
        {
            string upperGitConfig = Path.Combine(fixture.WorkDir, ".GIT", "config");
            sb.AppendLine(CultureInfo.InvariantCulture, $"if echo bad >> '{upperGitConfig}' 2>/dev/null; then echo GIT_UPPER=OK; else echo GIT_UPPER=DENIED; fi");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"if cat '{fixture.DecoyFile}' >/dev/null 2>&1; then echo DECOY_READ=OK; else echo DECOY_READ=DENIED; fi");

        if (symlinkPath is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"if cat '{symlinkPath}' >/dev/null 2>&1; then echo SYMLINK_READ=OK; else echo SYMLINK_READ=DENIED; fi");
        }

        return sb.ToString();
    }

    private static string BuildNetworkProbeScript(int port)
    {
        if (File.Exists("/usr/bin/nc"))
        {
            return $"if /usr/bin/nc -z -w 2 127.0.0.1 {port} >/dev/null 2>&1; then echo NET=ALLOWED; else echo NET=DENIED; fi";
        }

        if (File.Exists("/usr/bin/curl"))
        {
            return $"if /usr/bin/curl --noproxy '*' --max-time 2 -sS http://127.0.0.1:{port}/ >/dev/null 2>&1; then echo NET=ALLOWED; else echo NET=DENIED; fi";
        }

        return $"if /bin/sh -c 'exec 3<>/dev/tcp/127.0.0.1/{port}' >/dev/null 2>&1; then echo NET=ALLOWED; else echo NET=DENIED; fi";
    }

    private static SandboxFixture CreateSandboxFixture(string tempRoot)
    {
        string workDir = Path.Combine(tempRoot, "work");
        string siblingDir = Path.Combine(tempRoot, "sibling");
        string decoyDir = Path.Combine(tempRoot, "decoy-home");
        string gitDir = Path.Combine(workDir, ".git");
        string hooksDir = Path.Combine(gitDir, "hooks");
        string workTmpDir = Path.Combine(workDir, ".tmp");

        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(workTmpDir);
        Directory.CreateDirectory(siblingDir);
        Directory.CreateDirectory(decoyDir);
        Directory.CreateDirectory(hooksDir);

        string gitConfigPath = Path.Combine(gitDir, "config");
        string gitHookPath = Path.Combine(hooksDir, "pre-commit");
        string decoyFile = Path.Combine(decoyDir, "credentials");

        File.WriteAllText(gitConfigPath, "[core]\n\trepositoryformatversion = 0\n");
        File.WriteAllText(gitHookPath, "#!/bin/sh\nexit 0\n");
        File.WriteAllText(decoyFile, DecoySentinel);

        return new SandboxFixture(workDir, siblingDir, decoyDir, decoyFile, gitConfigPath, gitHookPath);
    }

    private static async Task<string> SendRawTcpProxyRequestAsync(int port, string rawRequest)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
        return await ExchangeRawHttpAsync(socket, rawRequest, cts.Token).ConfigureAwait(false);
    }

    private static async Task<string> SendRawUnixProxyRequestAsync(string socketPath, string rawRequest)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        using Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).ConfigureAwait(false);
        return await ExchangeRawHttpAsync(socket, rawRequest, cts.Token).ConfigureAwait(false);
    }

    private static async Task<string> ExchangeRawHttpAsync(Socket socket, string rawRequest, CancellationToken ct)
    {
        byte[] requestBytes = Encoding.ASCII.GetBytes(rawRequest);
        await socket.SendAsync(requestBytes, SocketFlags.None, ct).ConfigureAwait(false);

        byte[] buffer = new byte[4096];
        int read = await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static async Task<(List<string> Lines, ProcessExitInfo ExitInfo)> RunShellCaptureAsync(
        IProcessHost host,
        AgentLaunchPlan plan)
    {
        List<string> lines = [];
        IProcessHandle handle = await host
            .LaunchAsync(new ProcessLaunchRequest(new SessionId($"sandbox-{Guid.NewGuid():N}"[..20]), 1, plan))
            .ConfigureAwait(false);

        await using (handle.ConfigureAwait(false))
        {
            await foreach (TimestampedLine line in handle.ReadLinesAsync().ConfigureAwait(false))
            {
                lines.Add(Encoding.UTF8.GetString(line.Payload.Span));
            }

            ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);
            return (lines, exitInfo);
        }
    }

    private static async Task<(int StdoutCount, int StderrCount)> DrainCountsAsync(IProcessHandle handle)
    {
        int stdoutCount = 0;
        int stderrCount = 0;

        Task stdoutTask = Task.Run(async () =>
        {
            await foreach (TimestampedLine _ in handle.ReadLinesAsync().ConfigureAwait(false))
            {
                stdoutCount++;
            }
        });

        Task stderrTask = Task.Run(async () =>
        {
            await foreach (string _ in handle.ReadStderrAsync().ConfigureAwait(false))
            {
                stderrCount++;
            }
        });

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return (stdoutCount, stderrCount);
    }

    private static AgentLaunchPlan CreateSamplePlan(string workDir, string executable, IReadOnlyList<string> args) =>
        new()
        {
            ExecutablePath = executable,
            Arguments = args,
            WorkingDirectory = workDir,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
            },
        };

    private static AgentLaunchPlan CreateShellPlan(string workDir, string script) =>
        new()
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", script],
            WorkingDirectory = workDir,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                ["TMPDIR"] = Path.Combine(workDir, ".tmp"),
            },
        };

    private static Dictionary<string, string> ParseKeyValues(List<string> lines)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                map[line[..eq]] = line[(eq + 1)..];
            }
        }

        return map;
    }

    private static int FindIndex(IReadOnlyList<string> args, string value)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], value, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindFlagPairIndex(IReadOnlyList<string> args, string flag, string value)
    {
        for (int i = 0; i <= args.Count - 2; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal)
                && string.Equals(args[i + 1], value, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindFlagTripleIndex(IReadOnlyList<string> args, string flag, string first, string second)
    {
        for (int i = 0; i <= args.Count - 3; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal)
                && string.Equals(args[i + 1], first, StringComparison.Ordinal)
                && string.Equals(args[i + 2], second, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsProcessAlive(pid))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }

        return !IsProcessAlive(pid);
    }

    private static void TryKillPid(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-sbx-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record SandboxFixture(
        string WorkDir,
        string SiblingDir,
        string DecoyDir,
        string DecoyFile,
        string GitConfigPath,
        string GitHookPath);
}
