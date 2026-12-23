using System.Text;
using System.Text.Json;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;

namespace AgentSdk.Capabilities.Importers;

/// <summary>
/// AOT-safe JSON manifest loader and writer backed by the source-generated <see cref="CapabilitiesJsonContext"/>.
/// </summary>
public static class ManifestPackageLoader
{
    /// <summary>Deserializes an <see cref="AgentPackage"/> from JSON.</summary>
    /// <param name="json">JSON payload representing an agent package.</param>
    /// <returns>The deserialized agent package.</returns>
    public static AgentPackage LoadAgentJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, CapabilitiesJsonContext.Default.AgentPackage)
            ?? throw new JsonException("Failed to deserialize AgentPackage from JSON.");
    }

    /// <summary>Serializes an <see cref="AgentPackage"/> to JSON.</summary>
    /// <param name="agent">The agent package to serialize.</param>
    /// <returns>The formatted JSON string.</returns>
    public static string SaveAgentJson(AgentPackage agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return JsonSerializer.Serialize(agent, CapabilitiesJsonContext.Default.AgentPackage);
    }

    /// <summary>Reads and deserializes an <see cref="AgentPackage"/> JSON manifest file.</summary>
    /// <param name="filePath">Path to the JSON manifest file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The deserialized agent package.</returns>
    public static async Task<AgentPackage> LoadAgentFileAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string json = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct).ConfigureAwait(false);
        return LoadAgentJson(json);
    }

    /// <summary>Serializes and writes an <see cref="AgentPackage"/> JSON manifest file.</summary>
    /// <param name="filePath">Destination file path.</param>
    /// <param name="agent">The agent package to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task SaveAgentFileAsync(string filePath, AgentPackage agent, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(agent);
        EnsureParentDirectory(filePath);
        string json = SaveAgentJson(agent);
        await File.WriteAllTextAsync(filePath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    /// <summary>Deserializes a <see cref="SkillPackage"/> from JSON.</summary>
    /// <param name="json">JSON payload representing a skill package.</param>
    /// <returns>The deserialized skill package.</returns>
    public static SkillPackage LoadSkillJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, CapabilitiesJsonContext.Default.SkillPackage)
            ?? throw new JsonException("Failed to deserialize SkillPackage from JSON.");
    }

    /// <summary>Serializes a <see cref="SkillPackage"/> to JSON.</summary>
    /// <param name="skill">The skill package to serialize.</param>
    /// <returns>The formatted JSON string.</returns>
    public static string SaveSkillJson(SkillPackage skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        return JsonSerializer.Serialize(skill, CapabilitiesJsonContext.Default.SkillPackage);
    }

    /// <summary>Reads and deserializes a <see cref="SkillPackage"/> JSON manifest file.</summary>
    /// <param name="filePath">Path to the JSON manifest file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The deserialized skill package.</returns>
    public static async Task<SkillPackage> LoadSkillFileAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string json = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct).ConfigureAwait(false);
        return LoadSkillJson(json);
    }

    /// <summary>Serializes and writes a <see cref="SkillPackage"/> JSON manifest file.</summary>
    /// <param name="filePath">Destination file path.</param>
    /// <param name="skill">The skill package to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task SaveSkillFileAsync(string filePath, SkillPackage skill, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(skill);
        EnsureParentDirectory(filePath);
        string json = SaveSkillJson(skill);
        await File.WriteAllTextAsync(filePath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    /// <summary>Deserializes a polymorphic <see cref="CanonicalMcpServer"/> from JSON.</summary>
    /// <param name="json">JSON payload representing an MCP server definition.</param>
    /// <returns>The deserialized MCP server definition.</returns>
    public static CanonicalMcpServer LoadMcpServerJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, CapabilitiesJsonContext.Default.CanonicalMcpServer)
            ?? throw new JsonException("Failed to deserialize CanonicalMcpServer from JSON.");
    }

    /// <summary>Serializes a polymorphic <see cref="CanonicalMcpServer"/> to JSON.</summary>
    /// <param name="server">The MCP server definition to serialize.</param>
    /// <returns>The formatted JSON string.</returns>
    public static string SaveMcpServerJson(CanonicalMcpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return JsonSerializer.Serialize(server, CapabilitiesJsonContext.Default.CanonicalMcpServer);
    }

    /// <summary>Reads and deserializes a <see cref="CanonicalMcpServer"/> JSON manifest file.</summary>
    /// <param name="filePath">Path to the JSON manifest file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The deserialized MCP server definition.</returns>
    public static async Task<CanonicalMcpServer> LoadMcpServerFileAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string json = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct).ConfigureAwait(false);
        return LoadMcpServerJson(json);
    }

    /// <summary>Serializes and writes a <see cref="CanonicalMcpServer"/> JSON manifest file.</summary>
    /// <param name="filePath">Destination file path.</param>
    /// <param name="server">The MCP server definition to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task SaveMcpServerFileAsync(string filePath, CanonicalMcpServer server, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(server);
        EnsureParentDirectory(filePath);
        string json = SaveMcpServerJson(server);
        await File.WriteAllTextAsync(filePath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    private static void EnsureParentDirectory(string filePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }
}
