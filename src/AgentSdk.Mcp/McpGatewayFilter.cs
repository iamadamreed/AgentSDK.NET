namespace AgentSdk.Mcp;

/// <summary>
/// Filters tools exposed and callable through an <see cref="McpGateway"/> upstream route.
/// </summary>
public sealed record McpGatewayFilter
{
    /// <summary>
    /// Optional explicit allowlist of tool names. When non-null, only listed tools are permitted.
    /// </summary>
    public IReadOnlySet<string>? AllowTools { get; init; }

    /// <summary>
    /// Optional explicit denylist of tool names. Denied tools are always rejected.
    /// </summary>
    public IReadOnlySet<string>? DenyTools { get; init; }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="toolName"/> is permitted by this filter.
    /// </summary>
    /// <param name="toolName">Tool name to evaluate.</param>
    /// <returns><see langword="true"/> if allowed; otherwise <see langword="false"/>.</returns>
    public bool IsAllowed(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);

        if (DenyTools is not null && DenyTools.Contains(toolName))
        {
            return false;
        }

        if (AllowTools is not null)
        {
            return AllowTools.Contains(toolName);
        }

        return true;
    }
}
