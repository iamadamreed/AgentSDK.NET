namespace AgentSdk.Mcp;

/// <summary>
/// Identifies the payload kind carried by an <see cref="McpContentBlock"/>.
/// </summary>
public enum McpContentKind
{
    /// <summary>Plain text or JSON content.</summary>
    Text = 0,

    /// <summary>Base64-encoded image content.</summary>
    Image = 1,
}
