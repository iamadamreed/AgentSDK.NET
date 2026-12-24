using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Same-user IPC peer credential verification and bounded-length endpoint path helpers.
/// </summary>
internal static unsafe partial class HolderIpcPeerAuth
{
    private const int LinuxSolSocket = 1;
    private const int LinuxSoPeerCred = 17;
    private const int MaxUnixSocketPathBytes = 99;

    /// <summary>
    /// Verifies that the peer connected to <paramref name="socket"/> runs as the same effective user ID
    /// on Unix platforms. Always returns <see langword="true"/> on Windows where named pipes enforce ACLs.
    /// </summary>
    public static bool IsAuthorizedPeer(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        SafeSocketHandle handle = socket.SafeHandle;
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            int fd = checked((int)handle.DangerousGetHandle());
            uint expectedUid = NativeGetEuid();

            if (OperatingSystem.IsLinux())
            {
                return VerifyLinuxPeerUid(fd, expectedUid);
            }

            if (OperatingSystem.IsMacOS())
            {
                return VerifyMacOsPeerUid(fd, expectedUid);
            }

            return false;
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Computes a Unix domain socket path whose UTF-8 byte length is strictly less than 100 bytes
    /// (safe for macOS 104-byte <c>sun_path</c>).
    /// </summary>
    public static string ComputeUnixSocketPath(string stateDir, SessionId sessionId, ulong agentEpoch)
    {
        string preferred = Path.Combine(stateDir, "holder.sock");
        if (Encoding.UTF8.GetByteCount(preferred) <= MaxUnixSocketPathBytes)
        {
            return preferred;
        }

        string hashHex = ComputeShortHash(stateDir, sessionId, agentEpoch);
        string tempCandidate = Path.Combine(Path.GetTempPath(), $"aghs-{hashHex}.sock");
        if (Encoding.UTF8.GetByteCount(tempCandidate) <= MaxUnixSocketPathBytes)
        {
            return tempCandidate;
        }

        return $"/tmp/aghs-{hashHex}.sock";
    }

    /// <summary>
    /// Computes a deterministic Windows named pipe name for a session holder instance.
    /// </summary>
    public static string ComputeNamedPipeName(string stateDir, SessionId sessionId, ulong agentEpoch)
    {
        string hashHex = ComputeShortHash(stateDir, sessionId, agentEpoch);
        return $"agentsdk-holder-{hashHex}";
    }

    private static string ComputeShortHash(string stateDir, SessionId sessionId, ulong agentEpoch)
    {
        string material = FormattableString.Invariant($"{stateDir}\n{sessionId.Value}\n{agentEpoch}");
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        int byteCount = Encoding.UTF8.GetByteCount(material);
        Span<byte> utf8 = byteCount <= 512 ? stackalloc byte[byteCount] : new byte[byteCount];
        _ = Encoding.UTF8.GetBytes(material, utf8);
        _ = SHA256.HashData(utf8, digest);
        return Convert.ToHexStringLower(digest[..8]);
    }

    private static bool VerifyLinuxPeerUid(int fd, uint expectedUid)
    {
        LinuxUCred cred = default;
        uint credLen = (uint)sizeof(LinuxUCred);
        if (NativeGetSockOpt(fd, LinuxSolSocket, LinuxSoPeerCred, &cred, &credLen) != 0)
        {
            return false;
        }

        return credLen == (uint)sizeof(LinuxUCred) && cred.Uid == expectedUid;
    }

    private static bool VerifyMacOsPeerUid(int fd, uint expectedUid)
    {
        uint peerUid = uint.MaxValue;
        uint peerGid = uint.MaxValue;
        if (NativeGetPeerEid(fd, &peerUid, &peerGid) != 0)
        {
            return false;
        }

        return peerUid == expectedUid;
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint NativeGetEuid();

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static partial int NativeGetSockOpt(int sockfd, int level, int optname, void* optval, uint* optlen);

    [LibraryImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static partial int NativeGetPeerEid(int sockfd, uint* euid, uint* egid);

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxUCred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }
}
