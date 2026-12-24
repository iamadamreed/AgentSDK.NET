using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Request to reattach to a previously launched supervised process.
/// </summary>
/// <param name="SessionId">The owning session identifier.</param>
/// <param name="AgentEpoch">The monotonic agent process epoch for this session.</param>
/// <param name="AfterLine">Last already-processed stdout line number for idempotent replay.</param>
/// <param name="ExpectedIdentity">Optional expected OS-level identity used to reject PID reuse.</param>
public sealed record ProcessReattachRequest(
    SessionId SessionId,
    ulong AgentEpoch,
    ulong AfterLine = 0,
    ProcessIdentity? ExpectedIdentity = null);
