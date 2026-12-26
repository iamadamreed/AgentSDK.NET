using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AgentSdk.Hosting.Processes.Execution.Native;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Cross-platform process and process-tree signaling helpers for Linux, macOS, and Windows.
/// </summary>
internal static class PlatformProcessSignaler
{
    internal static void SendInterrupt(Process process, int processId)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

#if NET11_0_OR_GREATER
        try
        {
            _ = process.SafeHandle.Signal(PosixSignal.SIGINT);
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
#else
        _ = process;
        if (OperatingSystem.IsLinux())
        {
            _ = LinuxContainment.TryKillProcess(processId, LinuxContainment.SigInt);
        }
        else if (OperatingSystem.IsMacOS())
        {
            _ = MacOsContainment.TryKillProcess(processId, MacOsContainment.SigInt);
        }
#endif
    }

    internal static void SendGracefulTerminate(Process process, int processId, Win32JobObject? jobObject)
    {
        if (OperatingSystem.IsWindows())
        {
            if (jobObject is not null && jobObject.TryTerminate())
            {
                return;
            }

            TryKillProcessTree(process);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            LinuxContainment.KillProcessTreeSweep(processId, LinuxContainment.SigTerm);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacOsContainment.KillProcessTreeSweep(processId, MacOsContainment.SigTerm);
            return;
        }

        TryKillProcessTree(process);
    }

    internal static void KillTreeHard(
        Process process,
        int processId,
        Win32JobObject? jobObject,
        string? linuxCgroupPath)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = jobObject?.TryTerminate();
        }
        else if (OperatingSystem.IsLinux())
        {
            _ = LinuxContainment.TryKillCgroup(linuxCgroupPath);
            _ = LinuxContainment.TryKillProcessGroup(processId, LinuxContainment.SigKill);
        }
        else if (OperatingSystem.IsMacOS())
        {
            MacOsContainment.KillProcessTreeSweep(processId, MacOsContainment.SigKill);
        }

        TryKillProcessTree(process);
    }

    internal static void SendPlatformSignal(int pid, bool isHardKill)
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

    internal static void TryKillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Win32Exception)
        {
            // Best-effort termination during teardown.
        }
    }
}
