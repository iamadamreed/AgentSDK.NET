using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Pure-BCL, NativeAOT-compatible classic BPF (<c>sock_filter</c>) bytecode builder for Linux seccomp filters.
/// </summary>
public static class LinuxSeccompBpfBuilder
{
    private const int InstructionSizeBytes = 8;

    private const ushort BpfLdWordAbs = 0x0020;     // BPF_LD | BPF_W | BPF_ABS
    private const ushort BpfJmpJeqK = 0x0015;       // BPF_JMP | BPF_JEQ | BPF_K
    private const ushort BpfRetK = 0x0006;          // BPF_RET | BPF_K

    private const uint SeccompDataNrOffset = 0;     // offsetof(struct seccomp_data, nr)
    private const uint SeccompDataArchOffset = 4;   // offsetof(struct seccomp_data, arch)
    private const uint SeccompDataArg0Offset = 16;  // offsetof(struct seccomp_data, args[0]) (low 32 bits LE)

    private const uint AuditArchX8664 = 0xC000003E;
    private const uint AuditArchAarch64 = 0xC00000B7;

    private const uint SeccompRetKillProcess = 0x80000000;
    private const uint SeccompRetErrnoEperm = 0x00050001; // SECCOMP_RET_ERRNO | EPERM (1)
    private const uint SeccompRetAllow = 0x7FFF0000;

    private const uint AfUnix = 1;
    private const uint X64SocketSyscall = 41;
    private const uint Arm64SocketSyscall = 198;

    private static readonly uint[] s_x64DeniedSyscalls =
    [
        133, // mknod
        259, // mknodat
        101, // ptrace
        246, // kexec_load
        320, // kexec_file_load
        165, // mount
        166, // umount2
        155, // pivot_root
        272, // unshare
        308, // setns
        321, // bpf
        175, // init_module
        313, // finit_module
    ];

    private static readonly uint[] s_arm64DeniedSyscalls =
    [
        33,  // mknodat
        117, // ptrace
        104, // kexec_load
        294, // kexec_file_load
        40,  // mount
        39,  // umount2
        41,  // pivot_root
        97,  // unshare
        268, // setns
        280, // bpf
        105, // init_module
        273, // finit_module
    ];

    /// <summary>
    /// Builds a Linux classic BPF seccomp program matching <paramref name="policy"/> for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="policy">The sandbox policy determining syscall restrictions.</param>
    /// <param name="architecture">Target architecture (<see cref="Architecture.X64"/> or <see cref="Architecture.Arm64"/>). Defaults to the current process architecture.</param>
    /// <returns>Little-endian raw <c>sock_filter</c> bytes suitable for <c>bwrap --seccomp</c>.</returns>
    public static byte[] Build(SandboxPolicy policy, Architecture? architecture = null)
    {
        ArgumentNullException.ThrowIfNull(policy);

        Architecture targetArch = architecture ?? RuntimeInformation.ProcessArchitecture;
        (uint auditArch, uint[] deniedSyscalls, uint socketSyscall) = targetArch switch
        {
            Architecture.X64 => (AuditArchX8664, s_x64DeniedSyscalls, X64SocketSyscall),
            Architecture.Arm64 => (AuditArchAarch64, s_arm64DeniedSyscalls, Arm64SocketSyscall),
            _ => throw new PlatformNotSupportedException($"Seccomp BPF generation is not supported for architecture '{targetArch}'."),
        };

        bool blockUnix = policy.BlockHostUnixSockets;
        int instructionCount = 4 + deniedSyscalls.Length + (blockUnix ? 5 : 2);
        byte[] output = new byte[instructionCount * InstructionSizeBytes];
        int index = 0;

        // [0] Load seccomp_data.arch
        WriteInstruction(output, index++, BpfLdWordAbs, 0, 0, SeccompDataArchOffset);
        // [1] Match arch -> [3], mismatch -> [2] (KILL_PROCESS)
        WriteInstruction(output, index++, BpfJmpJeqK, 1, 0, auditArch);
        // [2] Kill process on architecture mismatch
        WriteInstruction(output, index++, BpfRetK, 0, 0, SeccompRetKillProcess);
        // [3] Load seccomp_data.nr
        WriteInstruction(output, index++, BpfLdWordAbs, 0, 0, SeccompDataNrOffset);

        // [4 .. 4+D-1] Denied syscall checks jumping forward to RET_ERRNO|EPERM.
        int epermJumpExtra = blockUnix ? 3 : 0;
        for (int i = 0; i < deniedSyscalls.Length; i++)
        {
            byte jumpToEperm = checked((byte)(deniedSyscalls.Length - i + epermJumpExtra));
            WriteInstruction(output, index++, BpfJmpJeqK, jumpToEperm, 0, deniedSyscalls[i]);
        }

        if (blockUnix)
        {
            // [4+D+0] nr == socket -> [4+D+1]; else -> [4+D+3] (ALLOW)
            WriteInstruction(output, index++, BpfJmpJeqK, 0, 2, socketSyscall);
            // [4+D+1] Load seccomp_data.args[0] (low 32 bits)
            WriteInstruction(output, index++, BpfLdWordAbs, 0, 0, SeccompDataArg0Offset);
            // [4+D+2] args[0] == AF_UNIX -> [4+D+4] (EPERM); else -> [4+D+3] (ALLOW)
            WriteInstruction(output, index++, BpfJmpJeqK, 1, 0, AfUnix);
        }

        // Default allow, followed by errno EPERM return target.
        WriteInstruction(output, index++, BpfRetK, 0, 0, SeccompRetAllow);
        WriteInstruction(output, index++, BpfRetK, 0, 0, SeccompRetErrnoEperm);

        return output;
    }

    /// <summary>
    /// Returns the number of 8-byte classic BPF instructions in <paramref name="bpfBytes"/>.
    /// </summary>
    /// <param name="bpfBytes">Raw <c>sock_filter</c> bytecode buffer.</param>
    /// <returns>The count of classic BPF instructions.</returns>
    public static int GetInstructionCount(byte[] bpfBytes)
    {
        ArgumentNullException.ThrowIfNull(bpfBytes);
        if (bpfBytes.Length % InstructionSizeBytes != 0)
        {
            throw new ArgumentException($"BPF bytecode length ({bpfBytes.Length}) must be a multiple of {InstructionSizeBytes} bytes.", nameof(bpfBytes));
        }

        return bpfBytes.Length / InstructionSizeBytes;
    }

    private static void WriteInstruction(byte[] buffer, int index, ushort code, byte jt, byte jf, uint k)
    {
        int offset = index * InstructionSizeBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), code);
        buffer[offset + 2] = jt;
        buffer[offset + 3] = jf;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4, 4), k);
    }
}
