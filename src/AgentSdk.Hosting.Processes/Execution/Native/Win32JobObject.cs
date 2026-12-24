using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Execution.Native;

/// <summary>
/// NativeAOT-safe Win32 Job Object wrapper enforcing kill-on-close, memory limits,
/// active-process caps, and hard CPU rate caps on Windows.
/// </summary>
internal sealed unsafe partial class Win32JobObject : IDisposable
{
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const int JobObjectCpuRateControlInformationClass = 15;

    private const uint JobObjectLimitActiveProcess = 0x0000_0008;
    private const uint JobObjectLimitProcessMemory = 0x0000_0100;
    private const uint JobObjectLimitJobMemory = 0x0000_0200;
    private const uint JobObjectLimitDieOnUnhandledException = 0x0000_0400;
    private const uint JobObjectLimitKillOnJobClose = 0x0000_2000;

    private const uint JobObjectCpuRateControlEnable = 0x0000_0001;
    private const uint JobObjectCpuRateControlHardCap = 0x0000_0004;

    private readonly SafeJobHandle _handle;
    private int _disposed;

    private Win32JobObject(SafeJobHandle handle)
    {
        _handle = handle;
    }

    internal static Win32JobObject? TryCreate(ProcessContainmentPolicy policy)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return TryCreateWindows(policy);
    }

    internal bool TryAssignProcess(Process process)
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            return AssignProcessToJobObject(_handle, process.Handle);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    internal bool TryTerminate(uint exitCode = 1)
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _disposed) != 0 || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        return TerminateJobObject(_handle, exitCode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _handle.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private static Win32JobObject? TryCreateWindows(ProcessContainmentPolicy policy)
    {
        nint rawHandle = CreateJobObjectW(nint.Zero, null);
        SafeJobHandle handle = new(rawHandle);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        if (!TryApplyLimits(handle, policy.Limits))
        {
            handle.Dispose();
            return null;
        }

        return new Win32JobObject(handle);
    }

    [SupportedOSPlatform("windows")]
    private static bool TryApplyLimits(SafeJobHandle handle, ProcessResourceLimits limits)
    {
        JobObjectExtendedLimitInformation extended = default;
        uint flags = JobObjectLimitKillOnJobClose | JobObjectLimitDieOnUnhandledException;

        if (limits.MemoryMaxBytes is long memoryMax && memoryMax > 0)
        {
            flags |= JobObjectLimitJobMemory | JobObjectLimitProcessMemory;
            nuint memoryLimit = (nuint)memoryMax;
            extended.JobMemoryLimit = memoryLimit;
            extended.ProcessMemoryLimit = memoryLimit;
        }

        if (limits.PidsMax is int pidsMax && pidsMax > 0)
        {
            flags |= JobObjectLimitActiveProcess;
            extended.BasicLimitInformation.ActiveProcessLimit = (uint)pidsMax;
        }

        extended.BasicLimitInformation.LimitFlags = flags;

        if (!SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformationClass,
                &extended,
                (uint)sizeof(JobObjectExtendedLimitInformation)))
        {
            return false;
        }

        if (limits.CpuQuotaPercent is int cpuPercent && cpuPercent > 0)
        {
            int cpuRate = Math.Clamp((cpuPercent * 100) / Math.Max(1, Environment.ProcessorCount), 1, 10_000);
            JobObjectCpuRateControlInformation cpuInfo = new()
            {
                ControlFlags = JobObjectCpuRateControlEnable | JobObjectCpuRateControlHardCap,
                CpuRate = (uint)cpuRate,
            };

            _ = SetInformationJobObject(
                handle,
                JobObjectCpuRateControlInformationClass,
                &cpuInfo,
                (uint)sizeof(JobObjectCpuRateControlInformation));
        }

        return true;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInfoClass,
        void* lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectCpuRateControlInformation
    {
        public uint ControlFlags;
        public uint CpuRate;
    }
}
