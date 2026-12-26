using System.Buffers;
using System.Runtime.InteropServices;

namespace AgentSdk.Hosting.Processes.Execution.Native;

/// <summary>
/// NativeAOT-safe macOS containment helpers using <c>libproc</c> for recursive descendant discovery,
/// tree physical footprint / CPU time sampling, and descendant kill sweeps.
/// </summary>
internal static unsafe partial class MacOsContainment
{
    internal const int SigInt = 2;
    internal const int SigKill = 9;
    internal const int SigTerm = 15;

    private const int RusageInfoV4 = 4;
    private const int MaxChildPidsPerNode = 1024;
    private const int MaxTreeProcesses = 2048;

    private static uint s_timebaseNumer;
    private static uint s_timebaseDenom;

    internal static bool TryKillProcess(int processId, int signal)
    {
        if (!OperatingSystem.IsMacOS() || processId <= 0)
        {
            return false;
        }

        return NativeKill(processId, signal) == 0;
    }

    internal static bool TryKillProcessGroup(int processId, int signal)
    {
        if (!OperatingSystem.IsMacOS() || processId <= 0 || NativeGetPgid(processId) != processId)
        {
            return false;
        }

        return NativeKill(-processId, signal) == 0;
    }

    internal static IReadOnlyList<int> CollectDescendants(int rootPid)
    {
        if (!OperatingSystem.IsMacOS() || rootPid <= 0)
        {
            return [];
        }

        List<int> descendants = [];
        HashSet<int> visited = [rootPid];
        Queue<int> queue = new();
        queue.Enqueue(rootPid);
        int[] buffer = ArrayPool<int>.Shared.Rent(MaxChildPidsPerNode);
        try
        {
            while (queue.Count > 0 && visited.Count < MaxTreeProcesses)
            {
                int currentPid = queue.Dequeue();
                int count;
                fixed (int* ptr = buffer)
                {
                    count = NativeListChildPids(currentPid, ptr, MaxChildPidsPerNode * sizeof(int));
                }

                if (count <= 0)
                {
                    continue;
                }

                int clamped = Math.Min(count, MaxChildPidsPerNode);
                for (int i = 0; i < clamped; i++)
                {
                    int childPid = buffer[i];
                    if (childPid > 0 && visited.Add(childPid))
                    {
                        descendants.Add(childPid);
                        queue.Enqueue(childPid);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(buffer);
        }

        return descendants;
    }

    internal static (long TotalPhysFootprintBytes, TimeSpan TotalCpuTime, int ProcessCount) SampleProcessTree(int rootPid)
    {
        if (!OperatingSystem.IsMacOS() || rootPid <= 0)
        {
            return (0, TimeSpan.Zero, 0);
        }

        long totalFootprint = 0;
        ulong totalMachCpu = 0;
        int sampled = 0;

        if (TryReadRusage(rootPid, out RusageInfoV4Data rootUsage))
        {
            totalFootprint += (long)Math.Min(rootUsage.RiPhysFootprint, long.MaxValue);
            totalMachCpu += rootUsage.RiUserTime + rootUsage.RiSystemTime;
            sampled++;
        }

        foreach (int descendantPid in CollectDescendants(rootPid))
        {
            if (TryReadRusage(descendantPid, out RusageInfoV4Data childUsage))
            {
                totalFootprint += (long)Math.Min(childUsage.RiPhysFootprint, long.MaxValue);
                totalMachCpu += childUsage.RiUserTime + childUsage.RiSystemTime;
                sampled++;
            }
        }

        TimeSpan cpuTime = MachTicksToTimeSpan(totalMachCpu);
        return (totalFootprint, cpuTime, sampled);
    }

    internal static void KillProcessTreeSweep(int rootPid, int signal)
    {
        if (!OperatingSystem.IsMacOS() || rootPid <= 0)
        {
            return;
        }

        IReadOnlyList<int> descendants = CollectDescendants(rootPid);
        _ = TryKillProcessGroup(rootPid, signal);

        // Terminate deepest descendants first before the root process.
        for (int i = descendants.Count - 1; i >= 0; i--)
        {
            _ = TryKillProcess(descendants[i], signal);
        }

        _ = TryKillProcess(rootPid, signal);
    }

    private static bool TryReadRusage(int pid, out RusageInfoV4Data data)
    {
        data = default;
        fixed (RusageInfoV4Data* ptr = &data)
        {
            return NativePidRusage(pid, RusageInfoV4, ptr) == 0;
        }
    }

    private static TimeSpan MachTicksToTimeSpan(ulong ticks)
    {
        if (ticks == 0)
        {
            return TimeSpan.Zero;
        }

        uint numer = Volatile.Read(ref s_timebaseNumer);
        uint denom = Volatile.Read(ref s_timebaseDenom);
        if (denom == 0)
        {
            MachTimebaseInfo info = default;
            if (NativeMachTimebaseInfo(&info) == 0 && info.Denom > 0)
            {
                numer = info.Numer;
                denom = info.Denom;
                Volatile.Write(ref s_timebaseNumer, numer);
                Volatile.Write(ref s_timebaseDenom, denom);
            }
            else
            {
                return TimeSpan.Zero;
            }
        }

        UInt128 nanoseconds = ((UInt128)ticks * numer) / denom;
        UInt128 timeSpanTicks = nanoseconds / 100;
        return timeSpanTicks >= long.MaxValue
            ? TimeSpan.MaxValue
            : TimeSpan.FromTicks((long)timeSpanTicks);
    }

    [LibraryImport("libproc", EntryPoint = "proc_listchildpids", SetLastError = true)]
    private static partial int NativeListChildPids(int pid, int* buffer, int buffersize);

    [LibraryImport("libproc", EntryPoint = "proc_pid_rusage", SetLastError = true)]
    private static partial int NativePidRusage(int pid, int flavor, RusageInfoV4Data* buffer);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int NativeKill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static partial int NativeGetPgid(int pid);

    [LibraryImport("libc", EntryPoint = "mach_timebase_info")]
    private static partial int NativeMachTimebaseInfo(MachTimebaseInfo* info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MachTimebaseInfo
    {
        public uint Numer;
        public uint Denom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RusageInfoV4Data
    {
        public fixed byte RiUuid[16];
        public ulong RiUserTime;
        public ulong RiSystemTime;
        public ulong RiPkgIdleWkups;
        public ulong RiInterruptWkups;
        public ulong RiPageins;
        public ulong RiWiredSize;
        public ulong RiResidentSize;
        public ulong RiPhysFootprint;
        public ulong RiProcStartAbstime;
        public ulong RiProcExitAbstime;
        public ulong RiChildUserTime;
        public ulong RiChildSystemTime;
        public ulong RiChildPkgIdleWkups;
        public ulong RiChildInterruptWkups;
        public ulong RiChildPageins;
        public ulong RiChildElapsedAbstime;
        public ulong RiDiskioBytesread;
        public ulong RiDiskioByteswritten;
        public ulong RiCpuTimeQosDefault;
        public ulong RiCpuTimeQosMaintenance;
        public ulong RiCpuTimeQosBackground;
        public ulong RiCpuTimeQosUtility;
        public ulong RiCpuTimeQosLegacy;
        public ulong RiCpuTimeQosUserInitiated;
        public ulong RiCpuTimeQosUserInteractive;
        public ulong RiBilledSystemTime;
        public ulong RiServicedSystemTime;
        public ulong RiLogicalWrites;
        public ulong RiLifetimeMaxPhysFootprint;
        public ulong RiInstructions;
        public ulong RiCycles;
        public ulong RiBilledEnergy;
        public ulong RiServicedEnergy;
        public ulong RiIntervalMaxPhysFootprint;
        public ulong RiRunnableTime;
    }
}
