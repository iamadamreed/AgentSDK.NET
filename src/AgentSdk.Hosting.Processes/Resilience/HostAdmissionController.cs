using AgentSdk.Abstractions.Hosting;

using System.Runtime.InteropServices;

namespace AgentSdk.Hosting.Processes.Resilience;

/// <summary>
/// Thread-safe host admission controller enforcing concurrency limits, memory load ceilings,
/// and cached disk-headroom checks before spawning supervised child processes.
/// </summary>
public sealed class HostAdmissionController : IHostAdmissionController
{
    private readonly HostAdmissionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CachedDiskProbe> _diskCache;

    private int _activeProcesses;
    private bool _hasMemoryProbe;
    private DateTimeOffset _lastMemoryProbeUtc;
    private double? _cachedMemoryLoadRatio;

    /// <summary>
    /// Initializes a new instance of the <see cref="HostAdmissionController"/> class.
    /// </summary>
    /// <param name="options">Optional admission thresholds. Defaults to <see cref="HostAdmissionOptions"/> defaults.</param>
    /// <param name="timeProvider">Optional clock used for probe cache expiration.</param>
    public HostAdmissionController(HostAdmissionOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new HostAdmissionOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diskCache = new Dictionary<string, CachedDiskProbe>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    /// <summary>Gets the number of currently active admitted process slots.</summary>
    public int ActiveProcessCount
    {
        get
        {
            lock (_gate)
            {
                return _activeProcesses;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<AdmissionDecision> TryAdmitProcessAsync(
        string workingDirectory,
        string? tempDirectory,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_activeProcesses >= _options.MaxConcurrentProcesses)
            {
                return ValueTask.FromResult(AdmissionDecision.Deny(
                    $"Active process count ({_activeProcesses}) reached maximum ({_options.MaxConcurrentProcesses}).",
                    _options.ProbeCacheInterval));
            }

            if (TryGetMemoryLoadRatio(now) is double memoryRatio && memoryRatio >= _options.MaxMemoryLoadRatio)
            {
                return ValueTask.FromResult(AdmissionDecision.Deny(
                    $"Host memory load ratio ({memoryRatio:F2}) exceeded threshold ({_options.MaxMemoryLoadRatio:F2}).",
                    _options.ProbeCacheInterval));
            }

            AdmissionDecision? diskRejection = CheckDiskHeadroom(workingDirectory, tempDirectory, now);
            if (diskRejection is not null)
            {
                return ValueTask.FromResult(diskRejection);
            }

            _activeProcesses++;
            return ValueTask.FromResult(AdmissionDecision.Allow);
        }
    }

    /// <inheritdoc />
    public void ReleaseProcessSlot()
    {
        lock (_gate)
        {
            if (_activeProcesses > 0)
            {
                _activeProcesses--;
            }
        }
    }

    private double? TryGetMemoryLoadRatio(DateTimeOffset now)
    {
        if (_hasMemoryProbe && now - _lastMemoryProbeUtc < _options.ProbeCacheInterval)
        {
            return _cachedMemoryLoadRatio;
        }

        double? ratio = null;
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        if (info.TotalAvailableMemoryBytes > 0)
        {
            ratio = Math.Clamp((double)info.MemoryLoadBytes / info.TotalAvailableMemoryBytes, 0.0, 1.0);
        }

        _hasMemoryProbe = true;
        _lastMemoryProbeUtc = now;
        _cachedMemoryLoadRatio = ratio;
        return ratio;
    }

    private AdmissionDecision? CheckDiskHeadroom(string workingDirectory, string? tempDirectory, DateTimeOffset now)
    {
        if (_options.MinFreeDiskBytes <= 0)
        {
            return null;
        }

        string? workRoot = TryGetDriveRoot(workingDirectory);
        if (workRoot is not null
            && TryGetAvailableFreeBytes(workRoot, now) is long workFreeBytes
            && workFreeBytes < _options.MinFreeDiskBytes)
        {
            return AdmissionDecision.Deny(
                $"Available disk space on '{workRoot}' ({workFreeBytes} bytes) is below minimum ({_options.MinFreeDiskBytes} bytes).",
                _options.ProbeCacheInterval);
        }

        if (!string.IsNullOrWhiteSpace(tempDirectory))
        {
            string? tempRoot = TryGetDriveRoot(tempDirectory);
            StringComparer comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            if (tempRoot is not null
                && !comparer.Equals(tempRoot, workRoot)
                && TryGetAvailableFreeBytes(tempRoot, now) is long tempFreeBytes
                && tempFreeBytes < _options.MinFreeDiskBytes)
            {
                return AdmissionDecision.Deny(
                    $"Available disk space on '{tempRoot}' ({tempFreeBytes} bytes) is below minimum ({_options.MinFreeDiskBytes} bytes).",
                    _options.ProbeCacheInterval);
            }
        }

        return null;
    }

    private long? TryGetAvailableFreeBytes(string driveRoot, DateTimeOffset now)
    {
        if (_diskCache.TryGetValue(driveRoot, out CachedDiskProbe cached)
            && now - cached.ProbedAtUtc < _options.ProbeCacheInterval)
        {
            return cached.AvailableBytes;
        }

        long? availableBytes = ProbeDriveFreeBytes(driveRoot);
        _diskCache[driveRoot] = new CachedDiskProbe(now, availableBytes);
        return availableBytes;
    }

    private static string? TryGetDriveRoot(string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(fullPath);
            return string.IsNullOrWhiteSpace(root) ? null : root;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static long? ProbeDriveFreeBytes(string driveRoot)
    {
        try
        {
            DriveInfo drive = new(driveRoot);
            return drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException or ArgumentException)
        {
            // Ignore virtual or inaccessible filesystems.
            return null;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct CachedDiskProbe(DateTimeOffset ProbedAtUtc, long? AvailableBytes);
}
