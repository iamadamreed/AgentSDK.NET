using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Decorates an <see cref="IProcessHost"/> to launch child processes inside OS-native sandboxes
/// (macOS Seatbelt or Linux Bubblewrap with optional seccomp BPF and host allowlist proxy).
/// </summary>
public sealed class SandboxedProcessHost : IProcessHost
{
    private const string MacOsSandboxExecPath = "/usr/bin/sandbox-exec";
    private const string ShSeccompWrapper = "bpf=\"$1\"; shift; exec \"$@\" 3<\"$bpf\"";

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

        SandboxPreflightResult preflight = await CheckPreflightAsync(ct).ConfigureAwait(false);
        if (!preflight.IsAvailable)
        {
            if (Policy.RequireIsolation)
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

    private async Task<IProcessHandle> LaunchOnMacOsAsync(ProcessLaunchRequest request, CancellationToken ct)
    {
        if (Policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat && Policy.RequireIsolation)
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
        try
        {
            string? proxySocketPath = Policy.ProxySocketPath;
            if (ShouldStartAllowlistProxy(Policy))
            {
                proxy = await HttpConnectAllowlistProxy.StartAsync(
                    Policy.AllowedEgressHosts,
                    useUnixSocket: true,
                    ct: ct).ConfigureAwait(false);
                proxySocketPath = proxy.UnixSocketPath;
            }

            string? seccompFdText = null;
            if (Policy.EnableSeccomp)
            {
                tempBpfPath = await WriteSeccompBpfFileAsync(Policy, ct).ConfigureAwait(false);
                seccompFdText = "3";
            }

            string bwrapPath = LinuxBwrapSandboxBuilder.DefaultFindExecutable("bwrap") ?? "bwrap";
            IReadOnlyList<string> bwrapArgs = LinuxBwrapSandboxBuilder.BuildArguments(
                request.Plan,
                Policy,
                seccompFdText,
                proxySocketPath);

            AgentLaunchPlan sandboxPlan = BuildLinuxWrappedPlan(request.Plan, bwrapPath, bwrapArgs, tempBpfPath);
            IProcessHandle handle = await _innerHost.LaunchAsync(request with { Plan = sandboxPlan }, ct)
                .ConfigureAwait(false);

            return proxy is null && tempBpfPath is null
                ? handle
                : new SandboxedProcessHandle(handle, proxy, tempBpfPath);
        }
        catch
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync().ConfigureAwait(false);
            }

            if (tempBpfPath is not null)
            {
                SandboxedProcessHandle.TryDeleteFile(tempBpfPath);
            }

            throw;
        }
    }

    private AgentLaunchPlan BuildLinuxWrappedPlan(
        AgentLaunchPlan originalPlan,
        string bwrapPath,
        IReadOnlyList<string> bwrapArgs,
        string? tempBpfPath)
    {
        string targetExe = bwrapPath;
        List<string> targetArgs = [.. bwrapArgs];

        if (tempBpfPath is not null)
        {
            // Open FD 3 immediately before execing bwrap so an outer pasta process cannot close it.
            // Positional parameters avoid any shell interpolation while working on both net10.0 and net11.0.
            targetArgs = ["-c", ShSeccompWrapper, "agentsdk-sandbox", tempBpfPath, targetExe, .. targetArgs];
            targetExe = "/bin/sh";
        }

        if (Policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat)
        {
            string pastaPath = LinuxBwrapSandboxBuilder.DefaultFindExecutable("pasta") ?? "pasta";
            targetArgs = ["--config-net", "--", targetExe, .. targetArgs];
            targetExe = pastaPath;
        }

        return originalPlan with
        {
            ExecutablePath = targetExe,
            Arguments = targetArgs,
        };
    }

    private static bool ShouldStartAllowlistProxy(SandboxPolicy policy) =>
        policy.NetworkMode == SandboxNetworkMode.ProxySocketAllowlist
        && string.IsNullOrWhiteSpace(policy.ProxySocketPath);

    private static Dictionary<string, string> WithProxyEnvironment(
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

    private static async Task<string> WriteSeccompBpfFileAsync(SandboxPolicy policy, CancellationToken ct)
    {
        byte[] bpfBytes = LinuxSeccompBpfBuilder.Build(policy);
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-seccomp-{Guid.NewGuid():N}.bpf");
        await File.WriteAllBytesAsync(path, bpfBytes, ct).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }
}
