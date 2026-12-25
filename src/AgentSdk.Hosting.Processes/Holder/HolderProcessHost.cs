using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Execution.Native;
using Microsoft.Extensions.Logging;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Out-of-process durable <see cref="IReattachableProcessHost"/> backed by <see cref="HolderServer"/>,
/// a CRC-32 checksummed binary frame journal, and same-user IPC (Unix domain sockets or Windows named pipes).
/// </summary>
public sealed partial class HolderProcessHost : IReattachableProcessHost, IAsyncDisposable
{
    private static readonly TimeSpan s_pollDelay = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan s_reapGrace = TimeSpan.FromSeconds(2);

    private readonly ProcessSupervisionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<HolderProcessHost>? _logger;
    private readonly string _stateRoot;
    private readonly ConcurrentDictionary<(string SessionId, ulong AgentEpoch), HolderServer> _hostedServers = new();
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="HolderProcessHost"/> class.
    /// </summary>
    /// <param name="options">Optional supervision, state directory, lease, and holder executable options.</param>
    /// <param name="timeProvider">Optional clock used for leases, polling, and frame timestamps.</param>
    /// <param name="logger">Optional logger receiving non-sensitive lifecycle diagnostics.</param>
    public HolderProcessHost(
        ProcessSupervisionOptions? options,
        TimeProvider? timeProvider,
        ILogger<HolderProcessHost>? logger)
        : this(options, timeProvider, logger, requireOutOfProcessHolder: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="HolderProcessHost"/> class with explicit
    /// out-of-process holder enforcement.
    /// </summary>
    /// <param name="options">Optional supervision, state directory, lease, and holder executable options.</param>
    /// <param name="timeProvider">Optional clock used for leases, polling, and frame timestamps.</param>
    /// <param name="logger">Optional logger receiving non-sensitive lifecycle diagnostics.</param>
    /// <param name="requireOutOfProcessHolder">
    /// When <see langword="true"/>, <see cref="LaunchAsync"/> fails closed with <see cref="AgentStartupException"/>
    /// if <see cref="ProcessSupervisionOptions.HolderExecutablePath"/> is missing or invalid instead of falling back
    /// to an in-process holder server.
    /// </param>
    public HolderProcessHost(
        ProcessSupervisionOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<HolderProcessHost>? logger = null,
        bool requireOutOfProcessHolder = false)
    {
        _options = options ?? new ProcessSupervisionOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        RequireOutOfProcessHolder = requireOutOfProcessHolder;
        _stateRoot = string.IsNullOrWhiteSpace(_options.StateRootDirectory)
            ? Path.Combine(Path.GetTempPath(), "agentsdk-holders")
            : Path.GetFullPath(_options.StateRootDirectory);
    }

    /// <summary>
    /// Gets a value indicating whether launching requires a valid out-of-process holder executable
    /// and must fail closed instead of falling back to in-process supervision.
    /// </summary>
    public bool RequireOutOfProcessHolder { get; }

    /// <summary>
    /// Resolves the current process executable path when valid for use as a self-hosted holder daemon.
    /// </summary>
    /// <returns>The rooted existing executable path, or <see langword="null"/> if unavailable or invalid.</returns>
    public static string? ResolveSelfHolderExecutable() => ResolveSelfHolderExecutableCore(Environment.ProcessPath);

    /// <inheritdoc />
    public async Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        bool useOutOfProcess = ResolveLaunchMode(_options.HolderExecutablePath, RequireOutOfProcessHolder);
        string stateDir = GetStateDirectory(request.SessionId, request.AgentEpoch);
        HolderFileSecurity.CreateRestrictedDirectory(stateDir);

        HolderMetadata metadata = useOutOfProcess
            ? await SpawnDetachedHolderProcessAsync(stateDir, request, ct).ConfigureAwait(false)
            : await StartInProcessHolderServerAsync(stateDir, request, ct).ConfigureAwait(false);

        HolderProcessHandle? handle = await ConnectAndAttachAsync(metadata, afterStdoutLine: 0, ct).ConfigureAwait(false);
        return handle ?? throw new IOException($"Failed to connect to holder IPC endpoint '{metadata.SocketOrPipePath}'.");
    }

    internal static string? ResolveSelfHolderExecutableCore(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)
            || candidatePath.Contains('\0', StringComparison.Ordinal)
            || candidatePath.Contains('\r', StringComparison.Ordinal)
            || candidatePath.Contains('\n', StringComparison.Ordinal)
            || !Path.IsPathRooted(candidatePath))
        {
            return null;
        }

        try
        {
            string fullPath = Path.GetFullPath(candidatePath);
            return File.Exists(fullPath) ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool ResolveLaunchMode(string? holderExecutablePath, bool requireOutOfProcessHolder)
    {
        if (string.IsNullOrWhiteSpace(holderExecutablePath))
        {
            if (requireOutOfProcessHolder)
            {
                throw new AgentStartupException(
                    "Out-of-process holder supervision is required, but HolderExecutablePath is not configured.");
            }

            return false;
        }

        if (!IsValidHolderExecutable(holderExecutablePath))
        {
            if (requireOutOfProcessHolder)
            {
                throw new AgentStartupException(
                    $"Out-of-process holder supervision is required, but HolderExecutablePath '{holderExecutablePath}' could not be resolved.");
            }

            // Preserve existing behavior when out-of-process mode is not strictly enforced.
            return true;
        }

        return true;
    }

    private static bool IsValidHolderExecutable(string executablePath)
    {
        if (executablePath.Contains('\0', StringComparison.Ordinal)
            || executablePath.Contains('\r', StringComparison.Ordinal)
            || executablePath.Contains('\n', StringComparison.Ordinal))
        {
            return false;
        }

        if (Path.IsPathRooted(executablePath))
        {
            return File.Exists(executablePath);
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (pathEnv.Length == 0)
        {
            return false;
        }

        string[] directories = pathEnv.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string directory in directories)
        {
            string candidate = Path.Combine(directory, executablePath);
            if (File.Exists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<ISupervisedProcessHandle?> TryReattachAsync(ProcessReattachRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        string stateDir = GetStateDirectory(request.SessionId, request.AgentEpoch);
        string metaPath = Path.Combine(stateDir, HolderFileSecurity.MetadataFileName);
        HolderMetadata? meta = await HolderFileSecurity
            .TryReadJsonAsync(metaPath, HolderJsonContext.Default.HolderMetadata, ct)
            .ConfigureAwait(false);
        if (meta is null || meta.Exited)
        {
            return null;
        }

        if (request.ExpectedIdentity is ProcessIdentity expected
            && (meta.ChildIdentity.ProcessId != expected.ProcessId
                || meta.ChildIdentity.StartTimeUtcTicks != expected.StartTimeUtcTicks))
        {
            return null;
        }

        if (!ProcessIdentityInspector.VerifyMatches(meta.ChildIdentity))
        {
            return null;
        }

        return await ConnectAndAttachAsync(meta, request.AfterLine, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    async Task<IProcessHandle?> IProcessHost.TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct)
    {
        return await TryReattachAsync(new ProcessReattachRequest(sessionId, agentEpoch), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OrphanProcessInfo>> EnumerateOrphansAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!Directory.Exists(_stateRoot))
        {
            return [];
        }

        List<OrphanProcessInfo> results = [];
        foreach (string sessionDir in EnumerateDirectoriesSafe(_stateRoot))
        {
            foreach (string epochDir in EnumerateDirectoriesSafe(sessionDir))
            {
                ct.ThrowIfCancellationRequested();
                string metaPath = Path.Combine(epochDir, HolderFileSecurity.MetadataFileName);
                HolderMetadata? meta = await HolderFileSecurity
                    .TryReadJsonAsync(metaPath, HolderJsonContext.Default.HolderMetadata, ct)
                    .ConfigureAwait(false);
                if (meta is null)
                {
                    continue;
                }

                bool isAlive = !meta.Exited && ProcessIdentityInspector.VerifyMatches(meta.ChildIdentity);
                results.Add(new OrphanProcessInfo(
                    meta.SessionId,
                    meta.AgentEpoch,
                    meta.ChildIdentity,
                    meta.LeaseExpiresAtUtc,
                    isAlive,
                    meta.StateDirectory));
            }
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<bool> ReapOrphanAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        string stateDir = GetStateDirectory(sessionId, agentEpoch);
        string metaPath = Path.Combine(stateDir, HolderFileSecurity.MetadataFileName);
        HolderMetadata? meta = await HolderFileSecurity
            .TryReadJsonAsync(metaPath, HolderJsonContext.Default.HolderMetadata, ct)
            .ConfigureAwait(false);
        if (meta is null)
        {
            return false;
        }

        bool reaped = await TerminateVerifiedProcessAsync(meta.ChildIdentity, ct).ConfigureAwait(false);
        if (meta.HolderProcessId != Environment.ProcessId)
        {
            ProcessIdentity holderIdentity = new(meta.HolderProcessId, meta.HolderStartTimeUtcTicks);
            _ = await TerminateVerifiedProcessAsync(holderIdentity, ct).ConfigureAwait(false);
        }
        else if (_hostedServers.TryRemove((sessionId.Value, agentEpoch), out HolderServer? server))
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }

        if (!OperatingSystem.IsWindows())
        {
            HolderFileSecurity.TryDeleteFile(meta.SocketOrPipePath);
        }

        LocalProcessHost.ZeroAndDeleteSecrets([], meta.SecretsDirectory);
        await HolderFileSecurity.WriteAtomicRestrictedJsonAsync(
            metaPath,
            meta with { Exited = true },
            HolderJsonContext.Default.HolderMetadata,
            ct).ConfigureAwait(false);

        return reaped;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (KeyValuePair<(string SessionId, ulong AgentEpoch), HolderServer> entry in _hostedServers)
        {
            if (_hostedServers.TryRemove(entry.Key, out HolderServer? server))
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<HolderMetadata> StartInProcessHolderServerAsync(
        string stateDir,
        ProcessLaunchRequest request,
        CancellationToken ct)
    {
        HolderServer server = new(stateDir, request, _options, _timeProvider);
        await server.StartAsync(ct).ConfigureAwait(false);
        _hostedServers[(request.SessionId.Value, request.AgentEpoch)] = server;

        string metaPath = Path.Combine(stateDir, HolderFileSecurity.MetadataFileName);
        return await HolderFileSecurity
            .TryReadJsonAsync(metaPath, HolderJsonContext.Default.HolderMetadata, ct)
            .ConfigureAwait(false)
            ?? throw new IOException($"Holder server started but metadata file '{metaPath}' could not be read.");
    }

    private async Task<HolderMetadata> SpawnDetachedHolderProcessAsync(
        string stateDir,
        ProcessLaunchRequest request,
        CancellationToken ct)
    {
        string specPath = Path.Combine(stateDir, HolderFileSecurity.LaunchSpecFileName);
        HolderLaunchSpec spec = HolderDaemon.ToLaunchSpec(request, _options);
        await HolderFileSecurity.WriteAtomicRestrictedJsonAsync(
            specPath,
            spec,
            HolderJsonContext.Default.HolderLaunchSpec,
            ct).ConfigureAwait(false);

        ProcessStartInfo startInfo = BuildHolderStartInfo(stateDir);
        if (_logger is not null)
        {
            LogSpawningHolder(_logger, request.SessionId.Value, request.AgentEpoch, _options.HolderExecutablePath!);
        }

        using Process? holderProcess = Process.Start(startInfo);
        if (holderProcess is null)
        {
            throw new IOException($"Failed to start holder executable '{_options.HolderExecutablePath}'.");
        }

        return await WaitForMetadataAsync(stateDir, ct).ConfigureAwait(false);
    }

    private ProcessStartInfo BuildHolderStartInfo(string stateDir)
    {
        // Leave UseShellExecute unset (defaults to false) so NativeAOT trims shell-execution code.
        ProcessStartInfo startInfo = new()
        {
            FileName = _options.HolderExecutablePath!,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };

#if NET11_0_OR_GREATER
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            startInfo.KillOnParentExit = false;
        }
#endif

        for (int i = 0; i < _options.HolderBaseArguments.Count; i++)
        {
            startInfo.ArgumentList.Add(_options.HolderBaseArguments[i]);
        }

        startInfo.ArgumentList.Add(HolderDaemon.HolderFlag);
        startInfo.ArgumentList.Add(stateDir);
        return startInfo;
    }

    private async Task<HolderMetadata> WaitForMetadataAsync(string stateDir, CancellationToken ct)
    {
        string metaPath = Path.Combine(stateDir, HolderFileSecurity.MetadataFileName);
        DateTimeOffset deadline = _timeProvider.GetUtcNow() + _options.ReattachConnectTimeout;

        while (_timeProvider.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            HolderMetadata? meta = await HolderFileSecurity
                .TryReadJsonAsync(metaPath, HolderJsonContext.Default.HolderMetadata, ct)
                .ConfigureAwait(false);
            if (meta is not null)
            {
                return meta;
            }

            await Task.Delay(s_pollDelay, _timeProvider, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for holder metadata file '{metaPath}'.");
    }

    private async Task<HolderProcessHandle?> ConnectAndAttachAsync(
        HolderMetadata meta,
        ulong afterStdoutLine,
        CancellationToken ct)
    {
        Stream? stream = await HolderIpcTransport
            .TryConnectClientAsync(meta.SocketOrPipePath, _options.ReattachConnectTimeout, _options.RequirePeerCredentialCheck, ct)
            .ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        try
        {
            return await PerformAttachHandshakeAsync(stream, meta, afterStdoutLine, ct).ConfigureAwait(false);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async Task<HolderProcessHandle?> PerformAttachHandshakeAsync(
        Stream stream,
        HolderMetadata meta,
        ulong afterStdoutLine,
        CancellationToken ct)
    {
        using SemaphoreSlim tempWriteLock = new(1, 1);
        HolderIpcCommand attachCmd = new()
        {
            Type = "attach",
            AfterStdoutLine = afterStdoutLine,
            AfterStderrLine = 0,
            LeaseTtlMs = Math.Max(1L, (long)_options.ParentLeaseTtl.TotalMilliseconds),
        };
        await HolderIpcTransport
            .WriteJsonLineAsync(stream, attachCmd, HolderJsonContext.Default.HolderIpcCommand, tempWriteLock, ct)
            .ConfigureAwait(false);

        // Transfer StreamReader ownership into HolderProcessHandle so buffered post-handshake frames are never lost.
        StreamReader reader = new(
            stream,
            HolderIpcTransport.Utf8NoBom,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        try
        {
            HolderIpcMessage? reply = await HolderIpcTransport
                .ReadJsonLineAsync(reader, HolderJsonContext.Default.HolderIpcMessage, ct)
                .ConfigureAwait(false);

            if (reply is null || !string.Equals(reply.Type, "attached", StringComparison.Ordinal))
            {
                reader.Dispose();
                await stream.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            ProcessIdentity identity = reply.Identity ?? meta.ChildIdentity;
            DateTimeOffset leaseExpires = reply.LeaseExpiresAtUtc ?? meta.LeaseExpiresAtUtc;
            return new HolderProcessHandle(stream, reader, identity, leaseExpires, _options, _timeProvider);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private async Task<bool> TerminateVerifiedProcessAsync(ProcessIdentity identity, CancellationToken ct)
    {
        if (!ProcessIdentityInspector.VerifyMatches(identity))
        {
            return false;
        }

        int pid = (int)identity.ProcessId;
        SendPlatformSignal(pid, isHardKill: false);

        DateTimeOffset deadline = _timeProvider.GetUtcNow() + s_reapGrace;
        while (_timeProvider.GetUtcNow() < deadline)
        {
            if (!ProcessIdentityInspector.VerifyMatches(identity))
            {
                return true;
            }

            await Task.Delay(s_pollDelay, _timeProvider, ct).ConfigureAwait(false);
        }

        if (ProcessIdentityInspector.VerifyMatches(identity))
        {
            SendPlatformSignal(pid, isHardKill: true);
        }

        return true;
    }

    private static void SendPlatformSignal(int pid, bool isHardKill)
    {
        if (OperatingSystem.IsLinux())
        {
            LinuxContainment.KillProcessTreeSweep(pid, isHardKill ? LinuxContainment.SigKill : LinuxContainment.SigTerm);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacOsContainment.KillProcessTreeSweep(pid, isHardKill ? MacOsContainment.SigKill : MacOsContainment.SigTerm);
            return;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already exited.
        }
    }

    private string GetStateDirectory(SessionId sessionId, ulong agentEpoch)
    {
        string epochSegment = agentEpoch.ToString(CultureInfo.InvariantCulture);
        string candidate = Path.GetFullPath(Path.Combine(_stateRoot, sessionId.Value, epochSegment));
        string normalizedRoot = _stateRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(normalizedRoot, StringComparison.Ordinal))
        {
            throw new ArgumentException("Session identifier escapes holder state root directory.", nameof(sessionId));
        }

        return candidate;
    }

    private static string[] EnumerateDirectoriesSafe(string path)
    {
        try
        {
            return Directory.GetDirectories(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Debug,
        Message = "Spawning detached holder for session {SessionId} epoch {AgentEpoch}: {ExecutablePath}.")]
    private static partial void LogSpawningHolder(
        ILogger logger,
        string sessionId,
        ulong agentEpoch,
        string executablePath);
}
