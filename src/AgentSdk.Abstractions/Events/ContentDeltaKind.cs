namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Classifies the semantic channel of a volatile <see cref="ContentDeltaEvent"/> chunk.
/// </summary>
public enum ContentDeltaKind
{
    /// <summary>Incremental assistant response text.</summary>
    Text = 0,

    /// <summary>Incremental model reasoning or extended thinking text.</summary>
    Thinking = 1,

    /// <summary>Incremental tool-call argument JSON fragment.</summary>
    ToolInputJson = 2,
}
