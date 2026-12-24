using System.Globalization;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Cross-platform NativeAOT-safe process identity inspector and Unix holder lifecycle helper.
/// </summary>
public static unsafe partial class ProcessIdentityInspector
{
    private const int LinuxPrSetChildSubreaper = 36;
    private const int LinuxSysPidfdOpen = 434;
    private const int LinuxScClkTck = 2;
    private const int LinuxEsrch = 3;

    private const int MacProcPidTBsdInfo = 3;
    private const int MacProcBsdInfoSize = 136;

    private const uint WindowsProcessQueryLimitedInformation = 0x1000;

    /// <summary>
    /// Inspects the OS-level identity of <paramref name="processId"/>, returning <see langword="null"/>
    /// if the process does not exist, has exited, or cannot be queried.
    /// </summary>
    /// <param name="processId">Operating-system process identifier.</param>
    /// <param name="holderProcessId">Optional supervising holder process identifier to embed in the result.</param>
    /// <returns>The stable <see cref="ProcessIdentity"/> if alive, otherwise <see langword="null"/>.</returns>
    public static ProcessIdentity? TryInspect(int processId, int? holderProcessId = null)
    {
        if (processId <= 0)
        {
            return null;
        }

        long? startTicks = TryGetStartTimeTicks(processId);
        if (startTicks is null)
        {
            return null;
        }

        return new ProcessIdentity(processId, startTicks.Value, holderProcessId);
    }

    /// <summary>
    /// Verifies that the process described by <paramref name="expected"/> is still alive and has the
    /// exact same start timestamp (rejecting PID reuse).
    /// </summary>
    /// <param name="expected">The previously captured process identity.</param>
    /// <returns><see langword="true"/> if alive with matching start timestamp; otherwise <see langword="false"/>.</returns>
    public static bool VerifyMatches(ProcessIdentity expected)
    {
        if (expected.ProcessId <= 0 || expected.ProcessId > int.MaxValue)
        {
            return false;
        }

        int pid = (int)expected.ProcessId;
        if (OperatingSystem.IsLinux() && !IsLinuxPidAlive(pid))
        {
            return false;
        }

        ProcessIdentity? current = TryInspect(pid);
        return current is not null && current.Value.StartTimeUtcTicks == expected.StartTimeUtcTicks;
    }

    /// <summary>
    /// Enables <c>PR_SET_CHILD_SUBREAPER</c> on Linux so orphaned grandchildren are adopted by the holder.
    /// Returns <see langword="false"/> on non-Linux operating systems or if the syscall fails.
    /// </summary>
    /// <returns><see langword="true"/> if subreaper mode was enabled; otherwise <see langword="false"/>.</returns>
    public static bool TryEnableChildSubreaper()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        return NativePrctl(LinuxPrSetChildSubreaper, 1, 0, 0, 0) == 0;
    }

    /// <summary>
    /// Moves the current process into its own POSIX process group (<c>setpgid(0, 0)</c>).
    /// Returns <see langword="false"/> on non-Unix operating systems or if the call fails.
    /// </summary>
    /// <returns><see langword="true"/> if the process became a process group leader; otherwise <see langword="false"/>.</returns>
    public static bool TryBecomeProcessGroupLeader()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        return NativeSetPgid(0, 0) == 0;
    }

    private static long? TryGetStartTimeTicks(int processId)
    {
        if (OperatingSystem.IsLinux())
        {
            return TryGetLinuxStartTimeTicks(processId);
        }

        if (OperatingSystem.IsMacOS())
        {
            return TryGetMacOsStartTimeTicks(processId);
        }

        if (OperatingSystem.IsWindows())
        {
            return TryGetWindowsStartTimeTicks(processId);
        }

        return null;
    }

    private static bool IsLinuxPidAlive(int processId)
    {
        nint fd = NativeSyscallPidfdOpen(LinuxSysPidfdOpen, processId, 0);
        if (fd >= 0)
        {
            _ = NativeClose((int)fd);
            return true;
        }

        int errno = Marshal.GetLastPInvokeError();
        return errno != LinuxEsrch;
    }

    private static long? TryGetLinuxStartTimeTicks(int processId)
    {
        try
        {
            string statPath = $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat";
            if (!File.Exists(statPath))
            {
                return null;
            }

            string stat = File.ReadAllText(statPath);
            if (!TryParseLinuxStat(stat, out char state, out ulong startTimeClkTicks))
            {
                return null;
            }

            if (state == 'Z')
            {
                return null;
            }

            return ConvertLinuxStartTicks(startTimeClkTicks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryParseLinuxStat(string stat, out char state, out ulong startTimeTicks)
    {
        state = '\0';
        startTimeTicks = 0;

        int closeParen = stat.LastIndexOf(')');
        if (closeParen < 0 || closeParen + 2 >= stat.Length)
        {
            return false;
        }

        // Field 3 (state) is immediately after ") ".
        ReadOnlySpan<char> afterComm = stat.AsSpan(closeParen + 2);
        state = afterComm[0];

        // Field 22 (starttime) is index 19 among whitespace-separated fields starting at field 3 (index 0).
        int fieldIndex = 0;
        ReadOnlySpan<char> remaining = afterComm;
        while (!remaining.IsEmpty)
        {
            int space = remaining.IndexOf(' ');
            ReadOnlySpan<char> token = space >= 0 ? remaining[..space] : remaining;
            if (fieldIndex == 19)
            {
                return ulong.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out startTimeTicks);
            }

            if (space < 0)
            {
                break;
            }

            remaining = remaining[(space + 1)..];
            fieldIndex++;
        }

        return false;
    }

    private static long ConvertLinuxStartTicks(ulong startTimeClkTicks)
    {
        long clkTck = NativeSysconf(LinuxScClkTck);
        long? bootTimeSec = TryReadLinuxBootTimeSeconds();
        if (clkTck <= 0 || bootTimeSec is null)
        {
            // Consistent monotonic fallback when btime or clk_tck is unavailable.
            return unchecked((long)startTimeClkTicks);
        }

        ulong uClkTck = (ulong)clkTck;
        ulong wholeSeconds = startTimeClkTicks / uClkTck;
        ulong remTicks = startTimeClkTicks % uClkTck;
        long offsetTicks = ((long)wholeSeconds * TimeSpan.TicksPerSecond)
            + (long)(((UInt128)remTicks * TimeSpan.TicksPerSecond) / uClkTck);
        return DateTimeOffset.UnixEpoch.UtcTicks
            + (bootTimeSec.Value * TimeSpan.TicksPerSecond)
            + offsetTicks;
    }

    private static long? TryReadLinuxBootTimeSeconds()
    {
        try
        {
            foreach (string line in File.ReadLines("/proc/stat"))
            {
                if (line.StartsWith("btime ", StringComparison.Ordinal))
                {
                    ReadOnlySpan<char> span = line.AsSpan(6).Trim();
                    return long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out long btime)
                        ? btime
                        : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall back to monotonic starttime ticks.
        }

        return null;
    }

    private static long? TryGetMacOsStartTimeTicks(int processId)
    {
        ProcBsdInfo info = default;
        int bytesReturned = NativeProcPidInfo(processId, MacProcPidTBsdInfo, 0, &info, MacProcBsdInfoSize);
        if (bytesReturned != MacProcBsdInfoSize || info.PbiPid != (uint)processId)
        {
            return null;
        }

        long secTicks = (long)info.PbiStartTvSec * TimeSpan.TicksPerSecond;
        long usecTicks = (long)info.PbiStartTvUsec * 10L;
        return DateTimeOffset.UnixEpoch.UtcTicks + secTicks + usecTicks;
    }

    private static long? TryGetWindowsStartTimeTicks(int processId)
    {
        nint handle = NativeOpenProcess(WindowsProcessQueryLimitedInformation, inheritHandle: false, (uint)processId);
        if (handle == 0)
        {
            return null;
        }

        try
        {
            if (!NativeGetProcessTimes(handle, out long creationFileTime, out long exitFileTime, out _, out _))
            {
                return null;
            }

            if (exitFileTime != 0)
            {
                return null;
            }

            return DateTimeOffset.FromFileTime(creationFileTime).UtcTicks;
        }
        finally
        {
            _ = NativeCloseHandle(handle);
        }
    }

    [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static partial int NativePrctl(int option, nint arg2, nint arg3, nint arg4, nint arg5);

    [LibraryImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static partial int NativeSetPgid(int pid, int pgid);

    [LibraryImport("libc", EntryPoint = "sysconf", SetLastError = true)]
    private static partial long NativeSysconf(int name);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial nint NativeSyscallPidfdOpen(nint syscallNumber, int pid, uint flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int NativeClose(int fd);

    [LibraryImport("libproc", EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static partial int NativeProcPidInfo(int pid, int flavor, ulong arg, ProcBsdInfo* buffer, int bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial nint NativeOpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "GetProcessTimes", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool NativeGetProcessTimes(
        nint processHandle,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool NativeCloseHandle(nint handle);

    [StructLayout(LayoutKind.Explicit, Size = MacProcBsdInfoSize)]
    private struct ProcBsdInfo
    {
        [FieldOffset(12)]
        public uint PbiPid;

        [FieldOffset(120)]
        public ulong PbiStartTvSec;

        [FieldOffset(128)]
        public ulong PbiStartTvUsec;
    }
}
