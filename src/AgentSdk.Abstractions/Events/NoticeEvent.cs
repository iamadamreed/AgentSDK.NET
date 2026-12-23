namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records structured diagnostic notices such as <c>cache.miss_on_resume</c> or <c>policy.denied</c>.
/// </summary>
public sealed record NoticeEvent : AgentEvent
{
    /// <summary>Gets the severity level (<c>"info"</c>, <c>"warning"</c>, or <c>"error"</c>).</summary>
    public required string Level { get; init; }

    /// <summary>Gets the stable diagnostic code.</summary>
    public required string Code { get; init; }

    /// <summary>Gets the human-readable message.</summary>
    public required string Message { get; init; }

    /// <summary>Gets optional structured JSON detail.</summary>
    public string? DataJson { get; init; }
}
