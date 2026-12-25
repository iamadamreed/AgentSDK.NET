namespace AgentSdk.Demo.Web;

public sealed record HolderRecoveryResultDto(
    bool Succeeded,
    int ChildPid,
    ulong ReattachedAfterLine,
    IReadOnlyList<string> InitialLines,
    IReadOnlyList<string> ReattachedLines,
    int DuplicateCount,
    long RecoveredTornBytes,
    bool PidReuseRejected,
    IReadOnlyList<HolderRecoveryStepDto> Steps);
