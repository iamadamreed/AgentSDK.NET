using System.Collections.Concurrent;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;

namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="ICapabilityRegistry"/> returning deterministically sorted views.
/// </summary>
public sealed class InMemoryCapabilityRegistry : ICapabilityRegistry
{
    private readonly ConcurrentDictionary<string, AgentPackage> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SkillPackage> _skills = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CanonicalMcpServer> _mcpServers = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes an empty <see cref="InMemoryCapabilityRegistry"/>.
    /// </summary>
    public InMemoryCapabilityRegistry()
    {
    }

    /// <summary>
    /// Initializes a new <see cref="InMemoryCapabilityRegistry"/> pre-populated with canonical assets.
    /// </summary>
    /// <param name="agents">Optional initial agent packages.</param>
    /// <param name="skills">Optional initial skill packages.</param>
    /// <param name="mcpServers">Optional initial MCP server definitions.</param>
    public InMemoryCapabilityRegistry(
        IEnumerable<AgentPackage>? agents = null,
        IEnumerable<SkillPackage>? skills = null,
        IEnumerable<CanonicalMcpServer>? mcpServers = null)
    {
        if (agents is not null)
        {
            foreach (AgentPackage agent in agents)
            {
                RegisterAgent(agent);
            }
        }

        if (skills is not null)
        {
            foreach (SkillPackage skill in skills)
            {
                RegisterSkill(skill);
            }
        }

        if (mcpServers is not null)
        {
            foreach (CanonicalMcpServer server in mcpServers)
            {
                RegisterMcpServer(server);
            }
        }
    }

    /// <inheritdoc />
    public void RegisterAgent(AgentPackage agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (string.IsNullOrWhiteSpace(agent.Slug))
        {
            throw new ArgumentException("Agent slug cannot be null or whitespace.", nameof(agent));
        }

        _agents[agent.Slug] = agent;
    }

    /// <inheritdoc />
    public void RegisterSkill(SkillPackage skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (string.IsNullOrWhiteSpace(skill.Name))
        {
            throw new ArgumentException("Skill name cannot be null or whitespace.", nameof(skill));
        }

        _skills[skill.Name] = skill;
    }

    /// <inheritdoc />
    public void RegisterMcpServer(CanonicalMcpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (string.IsNullOrWhiteSpace(server.Name))
        {
            throw new ArgumentException("MCP server name cannot be null or whitespace.", nameof(server));
        }

        _mcpServers[server.Name] = server;
    }

    /// <inheritdoc />
    public AgentPackage? GetAgent(string slug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        return _agents.TryGetValue(slug, out AgentPackage? agent) ? agent : null;
    }

    /// <inheritdoc />
    public SkillPackage? GetSkill(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _skills.TryGetValue(name, out SkillPackage? skill) ? skill : null;
    }

    /// <inheritdoc />
    public CanonicalMcpServer? GetMcpServer(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _mcpServers.TryGetValue(name, out CanonicalMcpServer? server) ? server : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentPackage> ListAgents()
    {
        List<AgentPackage> list = [.. _agents.Values];
        list.Sort(static (a, b) => string.CompareOrdinal(a.Slug, b.Slug));
        return list;
    }

    /// <inheritdoc />
    public IReadOnlyList<SkillPackage> ListSkills()
    {
        List<SkillPackage> list = [.. _skills.Values];
        list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list;
    }

    /// <inheritdoc />
    public IReadOnlyList<CanonicalMcpServer> ListMcpServers()
    {
        List<CanonicalMcpServer> list = [.. _mcpServers.Values];
        list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list;
    }
}
