using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;

namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Registry storing canonical agents, skills, and MCP server definitions.
/// </summary>
public interface ICapabilityRegistry
{
    /// <summary>Registers or replaces an agent definition keyed by <see cref="AgentPackage.Slug"/>.</summary>
    /// <param name="agent">The agent package to register.</param>
    void RegisterAgent(AgentPackage agent);

    /// <summary>Registers or replaces a skill definition keyed by <see cref="SkillPackage.Name"/>.</summary>
    /// <param name="skill">The skill package to register.</param>
    void RegisterSkill(SkillPackage skill);

    /// <summary>Registers or replaces an MCP server definition keyed by <see cref="CanonicalMcpServer.Name"/>.</summary>
    /// <param name="server">The MCP server definition to register.</param>
    void RegisterMcpServer(CanonicalMcpServer server);

    /// <summary>Gets a registered agent by slug, or <see langword="null"/> if absent.</summary>
    /// <param name="slug">The agent slug.</param>
    /// <returns>The matching agent package, or <see langword="null"/>.</returns>
    AgentPackage? GetAgent(string slug);

    /// <summary>Gets a registered skill by name, or <see langword="null"/> if absent.</summary>
    /// <param name="name">The skill name.</param>
    /// <returns>The matching skill package, or <see langword="null"/>.</returns>
    SkillPackage? GetSkill(string name);

    /// <summary>Gets a registered MCP server by name, or <see langword="null"/> if absent.</summary>
    /// <param name="name">The MCP server name.</param>
    /// <returns>The matching server definition, or <see langword="null"/>.</returns>
    CanonicalMcpServer? GetMcpServer(string name);

    /// <summary>Lists all registered agents sorted lexicographically by slug.</summary>
    /// <returns>A sorted snapshot of registered agent packages.</returns>
    IReadOnlyList<AgentPackage> ListAgents();

    /// <summary>Lists all registered skills sorted lexicographically by name.</summary>
    /// <returns>A sorted snapshot of registered skill packages.</returns>
    IReadOnlyList<SkillPackage> ListSkills();

    /// <summary>Lists all registered MCP servers sorted lexicographically by name.</summary>
    /// <returns>A sorted snapshot of registered MCP server definitions.</returns>
    IReadOnlyList<CanonicalMcpServer> ListMcpServers();
}
