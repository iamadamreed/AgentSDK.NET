using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution.Native;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Hosting.Processes.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

namespace AgentSdk.Harness.Tests;

public sealed class M10SandboxAndHolderHardeningTests
{
    [Test]
    public async Task HolderProcessHost_ResolveSelfHolderExecutable_Validates_Path()
    {
        string? selfPath = HolderProcessHost.ResolveSelfHolderExecutable();
        if (selfPath is not null)
        {
            await Assert.That(Path.IsPathRooted(selfPath)).IsTrue();
            await Assert.That(File.Exists(selfPath)).IsTrue();
        }

        await Assert.That(HolderProcessHost.ResolveSelfHolderExecutableCore(null)).IsNull();
        await Assert.That(HolderProcessHost.ResolveSelfHolderExecutableCore("   ")).IsNull();
        await Assert.That(HolderProcessHost.ResolveSelfHolderExecutableCore("relative/holder")).IsNull();
        await Assert.That(HolderProcessHost.ResolveSelfHolderExecutableCore(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}"))).IsNull();
        await Assert.That(HolderProcessHost.ResolveSelfHolderExecutableCore("/tmp/bad\0exe")).IsNull();
    }

    [Test]
    public async Task HolderProcessHost_Fails_Closed_When_OutOfProcess_Required_And_Executable_Missing_Or_Invalid()
    {
        string stateRoot = CreateTempDirectory();
        try
        {
            ProcessLaunchRequest request = new(
                new SessionId("holder-fail-closed"),
                1,
                CreateSamplePlan(stateRoot, "/bin/sh", ["-c", "true"]));

            HolderProcessHost missingHost = new(
                new ProcessSupervisionOptions { StateRootDirectory = stateRoot },
                timeProvider: null,
                logger: null,
                requireOutOfProcessHolder: true);
            await using (missingHost.ConfigureAwait(false))
            {
                await Assert.That(missingHost.RequireOutOfProcessHolder).IsTrue();
                await Assert.That(async () => await missingHost.LaunchAsync(request).ConfigureAwait(false))
                    .Throws<AgentStartupException>();
            }

            HolderProcessHost invalidHost = new(
                new ProcessSupervisionOptions
                {
                    StateRootDirectory = stateRoot,
                    HolderExecutablePath = Path.Combine(stateRoot, "does-not-exist-holder"),
                },
                timeProvider: null,
                logger: null,
                requireOutOfProcessHolder: true);
            await using (invalidHost.ConfigureAwait(false))
            {
                await Assert.That(async () => await invalidHost.LaunchAsync(request).ConfigureAwait(false))
                    .Throws<AgentStartupException>();
            }

            await Assert.That(HolderProcessHost.ResolveLaunchMode(null, requireOutOfProcessHolder: false)).IsFalse();
        }
        finally
        {
            DeleteDirectoryQuietly(stateRoot);
        }
    }

    [Test]
    public async Task Linux_Bwrap_Wraps_Pasta_Outermost_With_DieWithParent_And_Hardened_Flags()
    {
        string workDir = "/sandbox/work";
        AgentLaunchPlan plan = CreateSamplePlan(workDir, "/usr/bin/env", []);
        SandboxPolicy policy = new()
        {
            NetworkMode = SandboxNetworkMode.PastaUserspaceNat,
            EnableSeccomp = true,
        };

        AgentLaunchPlan wrapped = SandboxedProcessHost.BuildLinuxWrappedPlan(
            plan,
            policy,
            bwrapPath: "/usr/bin/bwrap",
            pastaPath: "/usr/bin/pasta",
            socatPath: null,
            seccompFdText: "3",
            proxySocketPath: null,
            tempBpfPath: "/tmp/test.bpf",
            tempEnvPath: null,
            pathExists: static path => string.Equals(path, "/etc/resolv.conf", StringComparison.Ordinal));

        await Assert.That(wrapped.ExecutablePath).IsEqualTo("/usr/bin/bwrap");
        await Assert.That(wrapped.Arguments[0]).IsEqualTo("--die-with-parent");
        await Assert.That(wrapped.Arguments).Contains("--share-net");
        await Assert.That(wrapped.Arguments).Contains("--tmpfs");
        await Assert.That(wrapped.Arguments).Contains("/run");
        await Assert.That(FindFlagTripleIndex(wrapped.Arguments, "--ro-bind", "/etc/resolv.conf", "/etc/resolv.conf"))
            .IsGreaterThanOrEqualTo(0);

        int dashDash = FindIndex(wrapped.Arguments, "--");
        await Assert.That(dashDash).IsGreaterThan(0);
        await Assert.That(wrapped.Arguments[dashDash + 1]).IsEqualTo("/usr/bin/pasta");
        await Assert.That(wrapped.Arguments).DoesNotContain("--seccomp");

        IReadOnlyList<string> pastaSlice = wrapped.Arguments.Skip(dashDash + 2).ToList();
        await Assert.That(pastaSlice).Contains("--config-net");
        await Assert.That(FindFlagPairIndex(pastaSlice, "-t", "none")).IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagPairIndex(pastaSlice, "-u", "none")).IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagPairIndex(pastaSlice, "-T", "none")).IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagPairIndex(pastaSlice, "-U", "none")).IsGreaterThanOrEqualTo(0);
        await Assert.That(pastaSlice).Contains("--no-map-gw");
        await Assert.That(pastaSlice).Contains("-4");
    }

    [Test]
    public async Task Linux_Pasta_BuildPastaArguments_Supports_UserNs_And_NetNs()
    {
        IReadOnlyList<string> args = LinuxBwrapSandboxBuilder.BuildPastaArguments(
            ["/bin/sh", "-c", "true"],
            userNamespacePath: "/proc/123/ns/user",
            netNamespacePath: "/proc/123/ns/net");

        await Assert.That(FindFlagPairIndex(args, "--userns", "/proc/123/ns/user")).IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagPairIndex(args, "--netns", "/proc/123/ns/net")).IsGreaterThanOrEqualTo(0);
        await Assert.That(args).Contains("--no-map-gw");
        await Assert.That(args).Contains("-4");
        int dashDash = FindIndex(args, "--");
        await Assert.That(args[dashDash + 1]).IsEqualTo("/bin/sh");
    }

    [Test]
    public async Task Linux_Bwrap_Isolates_ResolvConf_Adds_TmpfsRun_And_Sets_ProxyEnv_With_Socat_Bridge()
    {
        string workDir = "/sandbox/work";
        string proxySocket = "/sandbox/proxy/egress.sock";
        AgentLaunchPlan plan = CreateSamplePlan(workDir, "/usr/bin/curl", ["https://example.com"]);
        SandboxPolicy policy = new()
        {
            NetworkMode = SandboxNetworkMode.ProxySocketAllowlist,
            ProxySocketPath = proxySocket,
            EnableSeccomp = true,
        };

        AgentLaunchPlan wrapped = SandboxedProcessHost.BuildLinuxWrappedPlan(
            plan,
            policy,
            bwrapPath: "/usr/bin/bwrap",
            pastaPath: null,
            socatPath: "/usr/bin/socat",
            seccompFdText: "3",
            proxySocketPath: proxySocket,
            tempBpfPath: "/tmp/test.bpf",
            tempEnvPath: null,
            pathExists: static path => string.Equals(path, "/etc/resolv.conf", StringComparison.Ordinal));

        await Assert.That(wrapped.ExecutablePath).IsEqualTo("/bin/sh");
        await Assert.That(wrapped.Environment.ContainsKey("HTTP_PROXY")).IsTrue();
        await Assert.That(wrapped.Environment.ContainsKey("HTTPS_PROXY")).IsTrue();
        await Assert.That(wrapped.Environment.ContainsKey("http_proxy")).IsTrue();
        await Assert.That(wrapped.Environment.ContainsKey("https_proxy")).IsTrue();
        await Assert.That(FindFlagPairIndex(wrapped.Arguments, "--tmpfs", "/run")).IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagTripleIndex(wrapped.Arguments, "--ro-bind", "/dev/null", "/etc/resolv.conf"))
            .IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagTripleIndex(wrapped.Arguments, "--ro-bind", proxySocket, proxySocket))
            .IsGreaterThanOrEqualTo(0);
        await Assert.That(wrapped.Arguments).Contains("/usr/bin/socat");
        await Assert.That(wrapped.Arguments).Contains(proxySocket);
        await Assert.That(wrapped.Arguments).Contains("--seccomp");
    }

    [Test]
    public async Task Linux_Bwrap_Omits_Sensitive_Secrets_From_Setenv_And_Uses_Fd_Loader()
    {
        string workDir = "/sandbox/work";
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/bin:/bin",
            ["ANTHROPIC_API_KEY"] = "sk-ant-never-in-cmdline",
            ["GITHUB_TOKEN"] = "ghp-never-in-cmdline",
            ["TOKEN_FILE"] = "/sandbox/token.path",
        };
        AgentLaunchPlan plan = new()
        {
            ExecutablePath = "/usr/bin/env",
            Arguments = [],
            WorkingDirectory = workDir,
            Environment = env,
        };
        SandboxPolicy policy = new() { NetworkMode = SandboxNetworkMode.None };

        IReadOnlyList<string> args = LinuxBwrapSandboxBuilder.BuildArguments(
            plan,
            policy,
            seccompFdText: null,
            proxySocketPath: null,
            pathExists: static _ => false,
            secretEnvFdText: "4");

        await Assert.That(args).DoesNotContain("sk-ant-never-in-cmdline");
        await Assert.That(args).DoesNotContain("ghp-never-in-cmdline");
        await Assert.That(FindFlagTripleIndex(args, "--setenv", "TOKEN_FILE", "/sandbox/token.path"))
            .IsGreaterThanOrEqualTo(0);
        await Assert.That(FindFlagTripleIndex(args, "--setenv", "PATH", "/usr/bin:/bin"))
            .IsGreaterThanOrEqualTo(0);
        await Assert.That(args).Contains("agentsdk-env");
        await Assert.That(args).Contains("4");

        (_, IReadOnlyDictionary<string, string> sensitive) = LinuxBwrapSandboxBuilder.PartitionEnvironment(env);
        string script = LinuxBwrapSandboxBuilder.FormatSecretEnvironmentScript(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["TEST_SECRET"] = "a'b$c" });
        await Assert.That(sensitive.Count).IsEqualTo(2);
        await Assert.That(script).IsEqualTo("export TEST_SECRET='a'\\''b$c'\n");
    }

    [Test]
    public async Task Linux_Bwrap_Adds_Ancestor_SelfBinds_For_Protected_Paths_And_ReShadows_Git()
    {
        string workDir = "/sandbox/work";
        string protectedFile = "/sandbox/work/sub/dir/policy.json";
        string gitDir = "/sandbox/work/.git";
        AgentLaunchPlan plan = CreateSamplePlan(workDir, "/bin/sh", ["-c", "true"]);
        SandboxPolicy policy = new()
        {
            NetworkMode = SandboxNetworkMode.None,
            ReadOnlyGitMetadata = true,
            ExtraWritablePaths = [workDir],
        };

        IReadOnlyList<string> args = LinuxBwrapSandboxBuilder.BuildArguments(
            plan,
            policy,
            seccompFdText: null,
            proxySocketPath: null,
            pathExists: path => string.Equals(path, gitDir, StringComparison.Ordinal)
                || string.Equals(path, protectedFile, StringComparison.Ordinal),
            secretEnvFdText: null,
            protectedPaths: [protectedFile]);

        int subBind = FindFlagTripleIndex(args, "--bind", "/sandbox/work/sub", "/sandbox/work/sub");
        int dirBind = FindFlagTripleIndex(args, "--bind", "/sandbox/work/sub/dir", "/sandbox/work/sub/dir");
        int fileRoBind = FindFlagTripleIndex(args, "--ro-bind", protectedFile, protectedFile);
        int workBindLast = FindLastFlagTripleIndex(args, "--bind", workDir, workDir);
        int gitRoBind = FindFlagTripleIndex(args, "--ro-bind", gitDir, gitDir);

        await Assert.That(subBind).IsGreaterThanOrEqualTo(0);
        await Assert.That(dirBind).IsGreaterThan(subBind);
        await Assert.That(fileRoBind).IsGreaterThan(dirBind);
        await Assert.That(gitRoBind).IsGreaterThan(workBindLast);
    }

    [Test]
    [Arguments("/var/run/docker.sock")]
    [Arguments("/run/user/1000/podman/podman.sock")]
    [Arguments("/run/containerd/containerd.sock")]
    public async Task Container_Runtime_Sockets_Rejected_Unless_Explicitly_Allowed(string socketPath)
    {
        AgentLaunchPlan plan = CreateSamplePlan("/sandbox/work", "/bin/sh", []);
        SandboxPolicy roPolicy = new() { ExtraReadOnlyPaths = [socketPath] };
        SandboxPolicy rwPolicy = new() { ExtraWritablePaths = [socketPath] };
        SandboxPolicy allowedPolicy = new() { ExtraReadOnlyPaths = [socketPath], AllowContainerRuntimeSockets = true };

        await Assert.That(() => LinuxBwrapSandboxBuilder.BuildArguments(plan, roPolicy, pathExists: static _ => false))
            .Throws<AgentStartupException>();
        await Assert.That(() => LinuxBwrapSandboxBuilder.BuildArguments(plan, rwPolicy, pathExists: static _ => false))
            .Throws<AgentStartupException>();
        await Assert.That(() => MacOsSeatbeltProfileBuilder.BuildProfile(plan, roPolicy))
            .Throws<AgentStartupException>();

        IReadOnlyList<string> allowedArgs = LinuxBwrapSandboxBuilder.BuildArguments(plan, allowedPolicy, pathExists: static _ => false);
        await Assert.That(FindFlagTripleIndex(allowedArgs, "--ro-bind", socketPath, socketPath)).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    [Arguments(Architecture.X64)]
    [Arguments(Architecture.Arm64)]
    public async Task Seccomp_Permits_Stream_Unix_Only_When_Allowlisted_Proxy_Socket_Active(Architecture arch)
    {
        SandboxPolicy blockAllUnix = new() { BlockHostUnixSockets = true, NetworkMode = SandboxNetworkMode.None };
        SandboxPolicy allowProxyUnix = new()
        {
            BlockHostUnixSockets = true,
            NetworkMode = SandboxNetworkMode.ProxySocketAllowlist,
            ProxySocketPath = "/sandbox/proxy.sock",
        };
        SandboxPolicy allowAllUnix = new() { BlockHostUnixSockets = false };

        byte[] blockedBpf = LinuxSeccompBpfBuilder.Build(blockAllUnix, arch);
        byte[] proxyBpf = LinuxSeccompBpfBuilder.Build(allowProxyUnix, arch);
        byte[] openBpf = LinuxSeccompBpfBuilder.Build(allowAllUnix, arch);

        int openCount = LinuxSeccompBpfBuilder.GetInstructionCount(openBpf);
        int blockedCount = LinuxSeccompBpfBuilder.GetInstructionCount(blockedBpf);
        int proxyCount = LinuxSeccompBpfBuilder.GetInstructionCount(proxyBpf);

        await Assert.That(proxyCount).IsEqualTo(blockedCount + 3);
        await Assert.That(blockedCount).IsEqualTo(openCount + 3);

        // Verify the SOCK_TYPE_MASK (AND 0x0F) and SOCK_STREAM (1) checks are present in proxy BPF.
        bool foundAndMask = false;
        bool foundSockStream = false;
        for (int i = 0; i < proxyCount; i++)
        {
            int offset = i * 8;
            ushort code = BinaryPrimitives.ReadUInt16LittleEndian(proxyBpf.AsSpan(offset, 2));
            uint k = BinaryPrimitives.ReadUInt32LittleEndian(proxyBpf.AsSpan(offset + 4, 4));
            if (code == 0x0054 && k == 0x0F)
            {
                foundAndMask = true;
            }
            else if (code == 0x0015 && k == 1 && foundAndMask)
            {
                foundSockStream = true;
            }
        }

        await Assert.That(foundAndMask).IsTrue();
        await Assert.That(foundSockStream).IsTrue();
    }

    [Test]
    public async Task Seatbelt_Emits_Ancestor_Unlink_Denies_Protected_Paths_And_System_Denies()
    {
        AgentLaunchPlan plan = CreateSamplePlan("/sandbox/work", "/bin/sh", ["-c", "true"]);
        SandboxPolicy policy = new()
        {
            NetworkMode = SandboxNetworkMode.LoopbackOnly,
            ReadOnlyGitMetadata = true,
            DeniedReadPaths = ["/sandbox/secret/token.txt"],
        };

        string profile = MacOsSeatbeltProfileBuilder.BuildProfile(
            plan,
            policy,
            hostHomeDirectory: null,
            protectedPaths: ["/sandbox/work/sub/config.json"]);

        await Assert.That(profile).Contains("(deny mach-lookup (global-name-prefix \"com.apple.coreservices.\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny process-exec (literal \"/usr/bin/security\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny process-exec (literal \"/usr/bin/open\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny file-write-unlink (literal \"/sandbox/work\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny file-write-unlink (literal \"/sandbox/work/sub\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny file-write-unlink (literal \"/sandbox/secret\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(deny file-write* (subpath \"/sandbox/work/sub/config.json\"))", StringComparison.Ordinal);
        await Assert.That(profile).DoesNotContain("localhost:*", StringComparison.Ordinal);
        await Assert.That(profile).DoesNotContain("(allow network-outbound", StringComparison.Ordinal);
    }

    [Test]
    public async Task Seatbelt_LoopbackOnly_Allows_Only_Explicit_Ports()
    {
        AgentLaunchPlan plan = CreateSamplePlan("/sandbox/work", "/bin/sh", ["-c", "true"]);
        string profile = MacOsSeatbeltProfileBuilder.BuildProfile(
            plan,
            new SandboxPolicy
            {
                NetworkMode = SandboxNetworkMode.LoopbackOnly,
                AllowedLoopbackPorts = [18080, 19090],
            });

        await Assert.That(profile).DoesNotContain("localhost:*", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(allow network-outbound (remote ip \"localhost:18080\"))", StringComparison.Ordinal);
        await Assert.That(profile).Contains("(allow network-outbound (remote ip \"localhost:19090\"))", StringComparison.Ordinal);
    }

    [Test]
    public async Task SandboxedProcessHost_FailClosed_Helper_Respects_AllowUnsandboxedFallback()
    {
        await Assert.That(SandboxedProcessHost.ShouldFailClosedWhenUnavailable(new SandboxPolicy())).IsTrue();
        await Assert.That(SandboxedProcessHost.ShouldFailClosedWhenUnavailable(new SandboxPolicy { RequireIsolation = true, AllowUnsandboxedFallback = false })).IsTrue();
        await Assert.That(SandboxedProcessHost.ShouldFailClosedWhenUnavailable(new SandboxPolicy { RequireIsolation = true, AllowUnsandboxedFallback = true })).IsFalse();
        await Assert.That(SandboxedProcessHost.ShouldFailClosedWhenUnavailable(new SandboxPolicy { RequireIsolation = false, AllowUnsandboxedFallback = false })).IsFalse();
    }

    [Test]
    public async Task LinuxContainment_Applies_Cgroup_Memory_Max_And_High()
    {
        string cgroupDir = CreateTempDirectory();
        try
        {
            string maxPath = Path.Combine(cgroupDir, "memory.max");
            string highPath = Path.Combine(cgroupDir, "memory.high");
            await File.WriteAllTextAsync(maxPath, "max").ConfigureAwait(false);
            await File.WriteAllTextAsync(highPath, "max").ConfigureAwait(false);

            ProcessResourceLimits limits = new()
            {
                MemoryMaxBytes = 512L * 1024 * 1024,
                MemoryHighBytes = 384L * 1024 * 1024,
            };

            bool applied = LinuxContainment.TryApplyCgroupMemoryLimits(cgroupDir, limits, requireDedicatedScope: false);
            await Assert.That(applied).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(maxPath).ConfigureAwait(false)).IsEqualTo((512L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Assert.That(await File.ReadAllTextAsync(highPath).ConfigureAwait(false)).IsEqualTo((384L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            DeleteDirectoryQuietly(cgroupDir);
        }
    }

    [Test]
    public async Task CanonicalPathValidator_Recognizes_MacOs_System_Aliases()
    {
        await Assert.That(CanonicalPathValidator.IsMacOsSystemRootAlias("/var", "/private/var")).IsTrue();
        await Assert.That(CanonicalPathValidator.IsMacOsSystemRootAlias("/tmp", "/private/tmp")).IsTrue();
        await Assert.That(CanonicalPathValidator.IsMacOsSystemRootAlias("/etc", "/private/etc")).IsTrue();
        await Assert.That(CanonicalPathValidator.IsMacOsSystemRootAlias("/var/folders", "/other/dir")).IsFalse();
        await Assert.That(CanonicalPathValidator.NormalizeMacOsSystemAlias("/var/folders/abc/work")).IsEqualTo("/private/var/folders/abc/work");
        await Assert.That(CanonicalPathValidator.NormalizeMacOsSystemAlias("/tmp/work")).IsEqualTo("/private/tmp/work");
        await Assert.That(CanonicalPathValidator.NormalizeMacOsSystemAlias("/etc/hosts")).IsEqualTo("/private/etc/hosts");
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task CanonicalPathValidator_Rejects_Symlink_Ancestor_And_Accepts_Real_Directories()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string realWork = Path.Combine(tempRoot, "real-work");
            string realConfig = Path.Combine(tempRoot, "real-config");
            Directory.CreateDirectory(realWork);
            Directory.CreateDirectory(realConfig);

            (string canonWork, string canonConfig) = CanonicalPathValidator.ValidateLaunchDirectories(realWork, realConfig);
            await Assert.That(Path.IsPathRooted(canonWork)).IsTrue();
            await Assert.That(Path.IsPathRooted(canonConfig)).IsTrue();

            string linkDir = Path.Combine(tempRoot, "link-work");
            Directory.CreateSymbolicLink(linkDir, realWork);
            string nestedUnderLink = Path.Combine(linkDir, "child");

            await Assert.That(() => CanonicalPathValidator.ValidateDirectory(nestedUnderLink, "workingDirectory"))
                .Throws<UnauthorizedAccessException>();

            FakeProcessHost inner = new();
            SandboxedProcessHost host = new(inner, new SandboxPolicy { RequireIsolation = false });
            ProcessLaunchRequest req = new(
                new SessionId("symlink-workdir"),
                1,
                CreateSamplePlan(nestedUnderLink, "/bin/sh", ["-c", "true"]));
            await Assert.That(async () => await host.LaunchAsync(req).ConfigureAwait(false))
                .Throws<UnauthorizedAccessException>();
            await Assert.That(inner.LaunchRequests.Count).IsEqualTo(0);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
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

    private static int FindLastFlagTripleIndex(IReadOnlyList<string> args, string flag, string first, string second)
    {
        for (int i = args.Count - 3; i >= 0; i--)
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

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-{Guid.NewGuid():N}");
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
}
