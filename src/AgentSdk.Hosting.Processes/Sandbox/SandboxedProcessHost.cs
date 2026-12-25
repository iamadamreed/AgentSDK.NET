using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Decorates an <see cref="IProcessHost"/> to launch child processes inside OS-native sandboxes
/// (macOS Seatbelt or Linux Bubblewrap with optional <c>pasta</c> userspace NAT, seccomp BPF,
/// host allowlist proxy, and FD-backed secret environment delivery).
/// </summary>
public sealed class SandboxedProcessHost : IProcessHost
{
    private const string MacOsSandboxExecPath = "/usr/bin/sandbox-exec";
    private const string ShBpfWrapper = "bpf=\"$1\"; shift; exec \"$@\" 3<\"$bpf\"";
    private const string ShEnvWrapper = "envf=\"$1\"; shift; exec 4<\"$envf\"; rm -f \"$envf\"; exec \"$@\"";
    private const string ShBpfAndEnvWrapper =
        "bpf=\"$1\"; envf=\"$2\"; shift 2; exec 3<\"$bpf\" 4<\"$envf\"; rm -f \"$envf\"; exec \"$@\"";

    private readonly IProcessHost _innerHost;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxedProcessHost"/> class.
    /// </summary>
    /// <param name="innerHost">The underlying process host used to spawn sandboxed commands.</param>
    /// <param name="policy">Optional sandbox isolation policy. Defaults to a strict deny-network policy.</param>
    /// <param name="timeProvider">Optional clock reserved for host diagnostics.</param>
    public SandboxedProcessHost(
        IProcessHost innerHost,
        SandboxPolicy? policy = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(innerHost);
        _innerHost = innerHost;
        Policy = policy ?? new SandboxPolicy();
        _ = timeProvider;
    }

    /// <summary>Gets the sandbox isolation policy applied to launched processes.</summary>
    public SandboxPolicy Policy { get; }

    /// <summary>
    /// Probes whether the current host supports the configured sandbox backend.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The preflight result describing availability and any failure reason.</returns>
    public Task<SandboxPreflightResult> CheckPreflightAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (OperatingSystem.IsMacOS())
        {
            return Task.FromResult(MacOsSeatbeltProfileBuilder.CheckPreflight());
        }

        if (OperatingSystem.IsLinux())
        {
            bool requirePasta = Policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat;
            return Task.FromResult(LinuxBwrapSandboxBuilder.CheckPreflight(requirePasta: requirePasta));
        }

        return Task.FromResult(new SandboxPreflightResult(
            IsAvailable: false,
            Backend: "unsupported",
            FailureReason: $"No native sandbox backend is implemented for {RuntimeInformation.OSDescription}."));
    }

    /// <inheritdoc />
    public async Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        LinuxBwrapSandboxBuilder.ValidateContainerRuntimeSockets(Policy);

        if (Path.IsPathRooted(request.Plan.WorkingDirectory))
        {
            _ = CanonicalPathValidator.ValidateDirectory(
                request.Plan.WorkingDirectory,
                nameof(request.Plan.WorkingDirectory));
        }

        SandboxPreflightResult preflight = await CheckPreflightAsync(ct).ConfigureAwait(false);
        if (!preflight.IsAvailable)
        {
            if (ShouldFailClosedWhenUnavailable(Policy))
            {
                throw new AgentStartupException(
                    $"Sandbox backend '{preflight.Backend}' is unavailable: {preflight.FailureReason}");
            }

            return await _innerHost.LaunchAsync(request, ct).ConfigureAwait(false);
        }

        if (OperatingSystem.IsMacOS())
        {
            return await LaunchOnMacOsAsync(request, ct).ConfigureAwait(false);
        }

        return await LaunchOnLinuxAsync(request, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default) =>
        _innerHost.TryReattachAsync(sessionId, agentEpoch, ct);

    internal static bool ShouldFailClosedWhenUnavailable(SandboxPolicy policy) =>
        policy.RequireIsolation && !policy.AllowUnsandboxedFallback;

    internal static AgentLaunchPlan BuildLinuxWrappedPlan(
        AgentLaunchPlan originalPlan,
        SandboxPolicy policy,
        string bwrapPath,
        string? pastaPath,
        string? socatPath,
        string? seccompFdText,
        string? proxySocketPath,
        string? tempBpfPath,
        string? tempEnvPath,
        Func<string, bool>? pathExists = null)
    {
        IReadOnlyDictionary<string, string> effectiveEnv = ApplyLinuxProxyEnvironment(originalPlan.Environment, policy, proxySocketPath);
        AgentLaunchPlan bwrapInputPlan = BuildLinuxInnerCommandPlan(originalPlan, effectiveEnv, policy, pastaPath, socatPath, proxySocketPath);

        string? effectiveSeccompFd = policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat
            ? null
            : seccompFdText;
        string? secretEnvFdText = tempEnvPath is not null ? "4" : null;

        IReadOnlyList<string> bwrapArgs = LinuxBwrapSandboxBuilder.BuildArguments(
            bwrapInputPlan,
            policy,
            effectiveSeccompFd,
            proxySocketPath,
            pathExists,
            secretEnvFdText);

        // Keep bwrap outermost (with --die-with-parent) so pasta and child trees never orphan.
        string targetExe = bwrapPath;
        List<string> targetArgs = [.. bwrapArgs];
        string? outerBpf = effectiveSeccompFd is not null ? tempBpfPath : null;

        if (outerBpf is not null && tempEnvPath is not null)
        {
            targetArgs = ["-c", ShBpfAndEnvWrapper, "agentsdk-sandbox", outerBpf, tempEnvPath, targetExe, .. targetArgs];
            targetExe = "/bin/sh";
        }
        else if (outerBpf is not null)
        {
            targetArgs = ["-c", ShBpfWrapper, "agentsdk-sandbox", outerBpf, targetExe, .. targetArgs];
            targetExe = "/bin/sh";
        }
        else if (tempEnvPath is not null)
        {
            targetArgs = ["-c", ShEnvWrapper, "agentsdk-sandbox", tempEnvPath, targetExe, .. targetArgs];
            targetExe = "/bin/sh";
        }

        return originalPlan with
        {
            ExecutablePath = targetExe,
            Arguments = targetArgs,
            Environment = effectiveEnv,
        };
    }

    internal static Dictionary<string, string> WithProxyEnvironment(
        IReadOnlyDictionary<string, string> original,
        Uri proxyUri)
    {
        Dictionary<string, string> env = new(original, StringComparer.Ordinal);
        string uri = proxyUri.ToString();
        env["HTTP_PROXY"] = uri;
        env["HTTPS_PROXY"] = uri;
        env["http_proxy"] = uri;
        env["https_proxy"] = uri;
        return env;
    }

    private async Task<IProcessHandle> LaunchOnMacOsAsync(ProcessLaunchRequest request, CancellationToken ct)
    {
        if (Policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat && ShouldFailClosedWhenUnavailable(Policy))
        {
            throw new AgentStartupException("Sandbox network mode 'PastaUserspaceNat' is not supported on macOS Seatbelt.");
        }

        HttpConnectAllowlistProxy? proxy = null;
        try
        {
            SandboxPolicy effectivePolicy = Policy;
            IReadOnlyDictionary<string, string> effectiveEnv = request.Plan.Environment;

            if (ShouldStartAllowlistProxy(Policy))
            {
                // Use TCP loopback on macOS to avoid exceeding the 104-byte Unix sun_path limit.
                proxy = await HttpConnectAllowlistProxy.StartAsync(
                    Policy.AllowedEgressHosts,
                    useUnixSocket: false,
                    ct: ct).ConfigureAwait(false);

                effectivePolicy = Policy with { AllowedLoopbackPorts = [proxy.Port] };
                effectiveEnv = WithProxyEnvironment(request.Plan.Environment, proxy.ProxyUri);
            }

            string hostHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string profile = MacOsSeatbeltProfileBuilder.BuildProfile(request.Plan, effectivePolicy, hostHome);
            string[] args = ["-p", profile, "--", request.Plan.ExecutablePath, .. request.Plan.Arguments];

            AgentLaunchPlan sandboxPlan = request.Plan with
            {
                ExecutablePath = MacOsSandboxExecPath,
                Arguments = args,
                Environment = effectiveEnv,
            };

            IProcessHandle handle = await _innerHost.LaunchAsync(request with { Plan = sandboxPlan }, ct)
                .ConfigureAwait(false);

            return proxy is null ? handle : new SandboxedProcessHandle(handle, proxy, tempBpfPath: null);
        }
        catch
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task<IProcessHandle> LaunchOnLinuxAsync(ProcessLaunchRequest request, CancellationToken ct)
    {
        HttpConnectAllowlistProxy? proxy = null;
        string? tempBpfPath = null;
        string? tempEnvPath = null;
        try
        {
            (proxy, string? proxySocketPath) = await StartLinuxProxyIfNeededAsync(ct).ConfigureAwait(false);
            IReadOnlyDictionary<string, string> effectiveEnv = ApplyLinuxProxyEnvironment(request.Plan.Environment, Policy, proxySocketPath);
            (_, IReadOnlyDictionary<string, string> sensitiveEnv) = LinuxBwrapSandboxBuilder.PartitionEnvironment(effectiveEnv);
            tempEnvPath = sensitiveEnv.Count > 0 ? await WriteSecretEnvFileAsync(sensitiveEnv, ct).ConfigureAwait(false) : null;

            string? seccompFdText = null;
            if (Policy.EnableSeccomp && Policy.NetworkMode != SandboxNetworkMode.PastaUserspaceNat)
            {
                tempBpfPath = await WriteSeccompBpfFileAsync(Policy, proxySocketPath, ct).ConfigureAwait(false);
                seccompFdText = "3";
            }

            AgentLaunchPlan sandboxPlan = CreateLinuxPlan(request.Plan, seccompFdText, proxySocketPath, tempBpfPath, tempEnvPath);
            IProcessHandle handle = await _innerHost.LaunchAsync(request with { Plan = sandboxPlan }, ct).ConfigureAwait(false);
            return proxy is null && tempBpfPath is null ? handle : new SandboxedProcessHandle(handle, proxy, tempBpfPath);
        }
        catch
        {
            await CleanupLinuxArtifactsAsync(proxy, tempBpfPath, tempEnvPath).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(HttpConnectAllowlistProxy? Proxy, string? SocketPath)> StartLinuxProxyIfNeededAsync(CancellationToken ct)
    {
        if (!ShouldStartAllowlistProxy(Policy))
        {
            return (null, Policy.ProxySocketPath);
        }

        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy.StartAsync(
            Policy.AllowedEgressHosts,
            useUnixSocket: true,
            ct: ct).ConfigureAwait(false);
        return (proxy, proxy.UnixSocketPath);
    }

    private AgentLaunchPlan CreateLinuxPlan(
        AgentLaunchPlan originalPlan,
        string? seccompFdText,
        string? proxySocketPath,
        string? tempBpfPath,
        string? tempEnvPath)
    {
        string bwrapPath = LinuxBwrapSandboxBuilder.DefaultFindExecutable("bwrap") ?? "bwrap";
        string? pastaPath = Policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat
            ? (LinuxBwrapSandboxBuilder.DefaultFindExecutable("pasta") ?? "pasta")
            : null;
        string? socatPath = Policy.NetworkMode == SandboxNetworkMode.ProxySocketAllowlist
            ? LinuxBwrapSandboxBuilder.DefaultFindExecutable("socat")
            : null;

        return BuildLinuxWrappedPlan(
            originalPlan, Policy, bwrapPath, pastaPath, socatPath,
            seccompFdText, proxySocketPath, tempBpfPath, tempEnvPath);
    }

    private static async Task CleanupLinuxArtifactsAsync(
        HttpConnectAllowlistProxy? proxy,
        string? tempBpfPath,
        string? tempEnvPath)
    {
        if (proxy is not null)
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
        }

        if (tempBpfPath is not null)
        {
            SandboxedProcessHandle.TryDeleteFile(tempBpfPath);
        }

        if (tempEnvPath is not null)
        {
            SandboxedProcessHandle.TryDeleteFile(tempEnvPath);
        }
    }

    private static IReadOnlyDictionary<string, string> ApplyLinuxProxyEnvironment(
        IReadOnlyDictionary<string, string> originalEnv,
        SandboxPolicy policy,
        string? proxySocketPath)
    {
        if (policy.NetworkMode != SandboxNetworkMode.ProxySocketAllowlist
            || string.IsNullOrWhiteSpace(proxySocketPath))
        {
            return originalEnv;
        }

        Uri proxyUri = new UriBuilder("http", IPAddress.Loopback.ToString(), LinuxBwrapSandboxBuilder.DefaultProxyBridgePort).Uri;
        return WithProxyEnvironment(originalEnv, proxyUri);
    }

    private static AgentLaunchPlan BuildLinuxInnerCommandPlan(
        AgentLaunchPlan originalPlan,
        IReadOnlyDictionary<string, string> effectiveEnv,
        SandboxPolicy policy,
        string? pastaPath,
        string? socatPath,
        string? proxySocketPath)
    {
        List<string> innerCommand = [originalPlan.ExecutablePath, .. originalPlan.Arguments];

        if (policy.NetworkMode == SandboxNetworkMode.ProxySocketAllowlist
            && !string.IsNullOrWhiteSpace(proxySocketPath)
            && !string.IsNullOrWhiteSpace(socatPath))
        {
            IReadOnlyList<string> bridged = LinuxBwrapSandboxBuilder.BuildProxyBridgeCommand(
                proxySocketPath,
                innerCommand,
                LinuxBwrapSandboxBuilder.DefaultProxyBridgePort,
                socatPath);
            innerCommand = [.. bridged];
        }

        if (policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat)
        {
            string resolvedPasta = string.IsNullOrWhiteSpace(pastaPath) ? "pasta" : pastaPath;
            IReadOnlyList<string> pastaArgs = LinuxBwrapSandboxBuilder.BuildPastaArguments(innerCommand);
            innerCommand = [resolvedPasta, .. pastaArgs];
        }

        return originalPlan with
        {
            ExecutablePath = innerCommand[0],
            Arguments = innerCommand.Count > 1 ? innerCommand.GetRange(1, innerCommand.Count - 1) : [],
            Environment = effectiveEnv,
        };
    }

    private static bool ShouldStartAllowlistProxy(SandboxPolicy policy) =>
        policy.NetworkMode == SandboxNetworkMode.ProxySocketAllowlist
        && string.IsNullOrWhiteSpace(policy.ProxySocketPath);

    private static async Task<string> WriteSeccompBpfFileAsync(
        SandboxPolicy policy,
        string? proxySocketPath,
        CancellationToken ct)
    {
        byte[] bpfBytes = LinuxSeccompBpfBuilder.Build(policy, architecture: null, proxySocketPath);
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-seccomp-{Guid.NewGuid():N}.bpf");
        await WriteRestrictedTempFileAsync(path, bpfBytes, ct).ConfigureAwait(false);
        return path;
    }

    private static async Task<string> WriteSecretEnvFileAsync(
        IReadOnlyDictionary<string, string> sensitiveEnv,
        CancellationToken ct)
    {
        string script = LinuxBwrapSandboxBuilder.FormatSecretEnvironmentScript(sensitiveEnv);
        byte[] bytes = Encoding.UTF8.GetBytes(script);
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-env-{Guid.NewGuid():N}.sh");
        await WriteRestrictedTempFileAsync(path, bytes, ct).ConfigureAwait(false);
        return path;
    }

    private static async Task WriteRestrictedTempFileAsync(string path, byte[] content, CancellationToken ct)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        FileStream stream = new(path, options);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
