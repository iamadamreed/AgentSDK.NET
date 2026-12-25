using System.Globalization;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Execution.Native;

/// <summary>
/// NativeAOT-safe Linux containment helpers for process-group signaling, cgroup v2 inspection/kill,
/// and best-effort <c>prlimit</c> enforcement.
/// </summary>
internal static unsafe partial class LinuxContainment
{
    internal const int SigInt = 2;
    internal const int SigKill = 9;
    internal const int SigTerm = 15;

    private const int RlimitFsize = 1;
    private const int RlimitCore = 4;
    private const int RlimitNoFile = 7;
    private const string CgroupRoot = "/sys/fs/cgroup";

    internal static bool TryKillProcess(int processId, int signal)
    {
        if (!OperatingSystem.IsLinux() || processId <= 0)
        {
            return false;
        }

        return NativeKill(processId, signal) == 0;
    }

    internal static bool TryKillProcessGroup(int processId, int signal)
    {
        if (!OperatingSystem.IsLinux() || processId <= 0 || NativeGetPgid(processId) != processId)
        {
            return false;
        }

        return NativeKill(-processId, signal) == 0;
    }

    internal static void KillProcessTreeSweep(int rootPid, int signal)
    {
        if (!OperatingSystem.IsLinux() || rootPid <= 0)
        {
            return;
        }

        List<int> descendants = CollectDescendants(rootPid);
        _ = TryKillProcessGroup(rootPid, signal);

        // Terminate deepest descendants first before the root process.
        for (int i = descendants.Count - 1; i >= 0; i--)
        {
            _ = TryKillProcess(descendants[i], signal);
        }

        _ = TryKillProcess(rootPid, signal);
    }

    private static List<int> CollectDescendants(int rootPid)
    {
        Dictionary<int, List<int>> childrenByParent = ReadProcessTree();
        List<int> descendants = [];
        HashSet<int> visited = [rootPid];
        Queue<int> queue = new();
        queue.Enqueue(rootPid);

        while (queue.Count > 0 && visited.Count < 2048)
        {
            int current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out List<int>? children))
            {
                continue;
            }

            foreach (int child in children)
            {
                if (child > 0 && visited.Add(child))
                {
                    descendants.Add(child);
                    queue.Enqueue(child);
                }
            }
        }

        return descendants;
    }

    private static Dictionary<int, List<int>> ReadProcessTree()
    {
        Dictionary<int, List<int>> childrenByParent = [];
        try
        {
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                {
                    continue;
                }

                if (TryReadParentPid(Path.Combine(dir, "stat"), out int ppid) && ppid > 0)
                {
                    if (!childrenByParent.TryGetValue(ppid, out List<int>? children))
                    {
                        children = [];
                        childrenByParent[ppid] = children;
                    }

                    children.Add(pid);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort /proc snapshot during teardown.
        }

        return childrenByParent;
    }

    private static bool TryReadParentPid(string statPath, out int ppid)
    {
        ppid = 0;
        try
        {
            string stat = File.ReadAllText(statPath);
            int closeParen = stat.LastIndexOf(')');
            if (closeParen < 0 || closeParen + 4 >= stat.Length)
            {
                return false;
            }

            // Format after ") ": "<state> <ppid> ..."
            ReadOnlySpan<char> afterState = stat.AsSpan(closeParen + 2);
            int firstSpace = afterState.IndexOf(' ');
            if (firstSpace < 0)
            {
                return false;
            }

            ReadOnlySpan<char> rest = afterState[(firstSpace + 1)..];
            int secondSpace = rest.IndexOf(' ');
            ReadOnlySpan<char> ppidSpan = secondSpace >= 0 ? rest[..secondSpace] : rest;
            return int.TryParse(ppidSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out ppid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string? TryGetCgroupV2Path(int processId)
    {
        if (!OperatingSystem.IsLinux() || processId <= 0)
        {
            return null;
        }

        try
        {
            string procPath = $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/cgroup";
            if (!File.Exists(procPath))
            {
                return null;
            }

            foreach (string line in File.ReadLines(procPath))
            {
                if (line.StartsWith("0::", StringComparison.Ordinal))
                {
                    string relative = line[3..].Trim();
                    string candidate = string.IsNullOrEmpty(relative)
                        ? CgroupRoot
                        : Path.GetFullPath(Path.Combine(CgroupRoot, relative.TrimStart('/')));
                    return Directory.Exists(candidate) ? candidate : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cgroup v2 discovery.
        }

        return null;
    }

    internal static bool IsDedicatedScope(string? cgroupPath)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(cgroupPath))
        {
            return false;
        }

        string normalized = Path.GetFullPath(cgroupPath).TrimEnd('/');
        if (string.Equals(normalized, CgroupRoot, StringComparison.Ordinal))
        {
            return false;
        }

        string? selfPath = TryGetCgroupV2Path(Environment.ProcessId);
        if (string.IsNullOrEmpty(selfPath))
        {
            return false;
        }

        string normalizedSelf = Path.GetFullPath(selfPath).TrimEnd('/');
        if (string.Equals(normalized, normalizedSelf, StringComparison.Ordinal))
        {
            return false;
        }

        // Refuse to target any ancestor cgroup of the host process itself.
        string prefix = normalized + "/";
        return !normalizedSelf.StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static bool HasOomKillEvent(string? cgroupPath)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(cgroupPath))
        {
            return false;
        }

        try
        {
            string eventsPath = Path.Combine(cgroupPath, "memory.events");
            if (!File.Exists(eventsPath))
            {
                return false;
            }

            foreach (string line in File.ReadLines(eventsPath))
            {
                if (line.StartsWith("oom_kill ", StringComparison.Ordinal))
                {
                    ReadOnlySpan<char> value = line.AsSpan(9).Trim();
                    return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long count)
                        && count > 0;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort inspection.
        }

        return false;
    }

    internal static long? TryReadMemoryCurrentBytes(string? cgroupPath)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(cgroupPath))
        {
            return null;
        }

        try
        {
            string currentPath = Path.Combine(cgroupPath, "memory.current");
            if (!File.Exists(currentPath))
            {
                return null;
            }

            string text = File.ReadAllText(currentPath).Trim();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes) && bytes >= 0
                ? bytes
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool TryKillCgroup(string? cgroupPath)
    {
        if (!IsDedicatedScope(cgroupPath))
        {
            return false;
        }

        try
        {
            string killPath = Path.Combine(cgroupPath!, "cgroup.kill");
            if (!File.Exists(killPath))
            {
                return false;
            }

            File.WriteAllText(killPath, "1");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void TryApplyResourceLimits(int processId, ProcessResourceLimits limits)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess || processId <= 0)
        {
            return;
        }

        if (limits.DisableCoreDumps)
        {
            _ = TrySetLimit(processId, RlimitCore, 0, 0);
        }

        if (limits.MaxOpenFiles is int maxFiles && maxFiles > 0)
        {
            ulong limit = (ulong)maxFiles;
            _ = TrySetLimit(processId, RlimitNoFile, limit, limit);
        }

        if (limits.MaxFileSizeBytes is long maxFileSize && maxFileSize > 0)
        {
            ulong limit = (ulong)maxFileSize;
            _ = TrySetLimit(processId, RlimitFsize, limit, limit);
        }

        if (limits.MemoryMaxBytes is > 0 || limits.MemoryHighBytes is > 0)
        {
            string? cgroupPath = TryGetCgroupV2Path(processId);
            _ = TryApplyCgroupMemoryLimits(cgroupPath, limits);
        }
    }

    internal static bool TryApplyCgroupMemoryLimits(
        string? cgroupPath,
        ProcessResourceLimits limits,
        bool requireDedicatedScope = true)
    {
        if (string.IsNullOrWhiteSpace(cgroupPath))
        {
            return false;
        }

        if (requireDedicatedScope && !IsDedicatedScope(cgroupPath))
        {
            return false;
        }

        bool applied = false;
        if (limits.MemoryMaxBytes is long memoryMax && memoryMax > 0)
        {
            applied |= TryWriteCgroupFile(cgroupPath, "memory.max", memoryMax.ToString(CultureInfo.InvariantCulture));
        }

        if (limits.MemoryHighBytes is long memoryHigh && memoryHigh > 0)
        {
            applied |= TryWriteCgroupFile(cgroupPath, "memory.high", memoryHigh.ToString(CultureInfo.InvariantCulture));
        }

        return applied;
    }

    private static bool TryWriteCgroupFile(string cgroupPath, string fileName, string value)
    {
        try
        {
            string path = Path.Combine(cgroupPath, fileName);
            if (!File.Exists(path))
            {
                return false;
            }

            File.WriteAllText(path, value);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TrySetLimit(int processId, int resource, ulong softLimit, ulong hardLimit)
    {
        RLimit limit = new()
        {
            RlimCur = softLimit,
            RlimMax = hardLimit,
        };

        return NativePrlimit(processId, resource, &limit, null) == 0;
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int NativeKill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static partial int NativeGetPgid(int pid);

    [LibraryImport("libc", EntryPoint = "prlimit", SetLastError = true)]
    private static partial int NativePrlimit(int pid, int resource, RLimit* newLimit, RLimit* oldLimit);

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit
    {
        public ulong RlimCur;
        public ulong RlimMax;
    }
}
