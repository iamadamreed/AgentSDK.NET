namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Runtime permission evaluation request raised by a harness tool callback.
/// </summary>
/// <param name="RequestId">Correlation identifier from the harness wire protocol.</param>
/// <param name="RawToolName">Provider-native tool name.</param>
/// <param name="CanonicalKind">Mapped canonical tool kind.</param>
/// <param name="InputJson">Raw JSON object string of tool arguments.</param>
public sealed record ToolPermissionRequest(
    string RequestId,
    string RawToolName,
    CanonicalToolKind CanonicalKind,
    string InputJson);
