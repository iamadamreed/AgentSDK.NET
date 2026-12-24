namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire representation of a single gate evaluation finding.
/// </summary>
/// <param name="Check">The check or rule identifier that emitted the finding.</param>
/// <param name="Severity">The severity classification of the finding.</param>
/// <param name="Message">The human-readable finding description.</param>
/// <param name="Path">Optional file path associated with the finding.</param>
/// <param name="Line">Optional 1-based line number associated with the finding.</param>
public sealed record GateFindingWireItem(
    string Check,
    string Severity,
    string Message,
    string? Path = null,
    int? Line = null);
