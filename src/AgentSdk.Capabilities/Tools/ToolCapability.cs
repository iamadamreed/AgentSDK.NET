namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Provider-agnostic tool capability categories used in agent policies and skill grants.
/// </summary>
public enum ToolCapability
{
    /// <summary>Read files from the workspace.</summary>
    FileRead = 1,

    /// <summary>Search or glob files in the workspace.</summary>
    FileSearch = 2,

    /// <summary>Create, edit, or delete files in the workspace.</summary>
    FileWrite = 3,

    /// <summary>Execute shell or subprocess commands.</summary>
    ShellExec = 4,

    /// <summary>Fetch external HTTP/HTTPS web content.</summary>
    WebFetch = 5,

    /// <summary>Perform web searches.</summary>
    WebSearch = 6,

    /// <summary>Invoke tools exposed by attached MCP servers.</summary>
    McpAccess = 7,

    /// <summary>Discover or search deferred tool schemas (for example <c>ToolSearch</c> or <c>search_tool</c>).</summary>
    ToolDiscovery = 8,

    /// <summary>Invoke a staged skill package (for example Claude <c>Skill</c>).</summary>
    SkillInvoke = 9,
}
