using System.Globalization;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Cross-platform exit status and POSIX/Windows signal classifier for terminated child processes.
/// </summary>
internal static class ProcessExitClassifier
{
    private const int WindowsStatusNoMemory = unchecked((int)0xC0000017);
    private const int WindowsStatusCommitmentLimit = unchecked((int)0xC000012D);
    private const int WindowsErrorNotEnoughMemory = 8;

    internal static ProcessExitReason ClassifyExitReason(
        int? exitCode,
        string? signalName,
        bool wasSignaled,
        bool explicitTerminate,
        bool killedForMemory,
        bool cgroupOom)
    {
        if (killedForMemory)
        {
            return ProcessExitReason.MemoryLimitExceeded;
        }

        if (cgroupOom || IsWindowsMemoryExitCode(exitCode) || (exitCode == 137 && !explicitTerminate))
        {
            return ProcessExitReason.Oom;
        }

        if (exitCode == 0 && !explicitTerminate && !wasSignaled)
        {
            return ProcessExitReason.Normal;
        }

        if (IsCrashSignal(signalName))
        {
            return ProcessExitReason.Crash;
        }

        if (wasSignaled || explicitTerminate)
        {
            return ProcessExitReason.Signaled;
        }

        return ProcessExitReason.NonZeroExit;
    }

#if NET11_0_OR_GREATER
    internal static string? ResolveSignalName(PosixSignal? signal, int? exitCode)
    {
        if (OperatingSystem.IsWindows() || signal is null)
        {
            return ResolveSignalNameFromExitCode(exitCode);
        }

        return signal.Value switch
        {
            PosixSignal.SIGHUP => "SIGHUP",
            PosixSignal.SIGINT => "SIGINT",
            PosixSignal.SIGQUIT => "SIGQUIT",
            PosixSignal.SIGTERM => "SIGTERM",
            PosixSignal.SIGKILL => "SIGKILL",
            _ => MapNumericSignal((int)signal.Value) ?? ResolveSignalNameFromExitCode(exitCode),
        };
    }
#endif

    internal static string? ResolveSignalNameFromExitCode(int? exitCode)
    {
        if (OperatingSystem.IsWindows() || exitCode is null || exitCode.Value <= 128)
        {
            return null;
        }

        return MapNumericSignal(exitCode.Value - 128);
    }

    private static bool IsWindowsMemoryExitCode(int? exitCode)
    {
        if (!OperatingSystem.IsWindows() || exitCode is null)
        {
            return false;
        }

        return exitCode.Value is WindowsStatusNoMemory or WindowsStatusCommitmentLimit or WindowsErrorNotEnoughMemory;
    }

    private static bool IsCrashSignal(string? signalName) =>
        signalName is "SIGSEGV" or "SIGABRT" or "SIGBUS" or "SIGILL" or "SIGFPE" or "SIGSYS";

    private static string? MapNumericSignal(int signalNumber) => signalNumber switch
    {
        4 => "SIGILL",
        6 => "SIGABRT",
        7 when OperatingSystem.IsLinux() => "SIGBUS",
        8 => "SIGFPE",
        9 => "SIGKILL",
        10 when OperatingSystem.IsMacOS() => "SIGBUS",
        11 => "SIGSEGV",
        12 when OperatingSystem.IsMacOS() => "SIGSYS",
        15 => "SIGTERM",
        31 when OperatingSystem.IsLinux() => "SIGSYS",
        > 0 => string.Concat("SIG", signalNumber.ToString(CultureInfo.InvariantCulture)),
        _ => null,
    };
}
