using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentSdk.Hosting.Processes.Execution.Native;

/// <summary>
/// Wraps a native Win32 Job Object handle and releases it via <c>CloseHandle</c>.
/// </summary>
internal sealed partial class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal SafeJobHandle()
        : base(ownsHandle: true)
    {
    }

    internal SafeJobHandle(nint preexistingHandle)
        : base(ownsHandle: true)
    {
        SetHandle(preexistingHandle);
    }

    protected override bool ReleaseHandle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        return CloseHandle(handle);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
