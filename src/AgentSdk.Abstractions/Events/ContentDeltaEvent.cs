namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Volatile streaming text delta emitted with <see cref="AgentEvent.Sequence"/> equal to <c>0</c>.
/// </summary>
public sealed record ContentDeltaEvent : AgentEvent
{
    /// <summary>Gets the parent transcript item identifier.</summary>
    public required string ItemId { get; init; }

    /// <summary>Gets the UTF-8 byte offset of this delta within the item.</summary>
    public required ulong ByteOffset { get; init; }

    /// <summary>Gets the incremental text chunk.</summary>
    public required string DeltaText { get; init; }

    /// <summary>Gets the semantic channel of this delta chunk.</summary>
    public ContentDeltaKind Kind { get; init; } = ContentDeltaKind.Text;

    /// <summary>Gets the optional parent tool-use identifier attributing this delta to a nested subagent invocation.</summary>
    public string? ParentToolUseId { get; init; }
}
