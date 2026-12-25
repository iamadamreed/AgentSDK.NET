using System.Collections.Concurrent;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Registries;

/// <summary>
/// Watchable JetStream KV-backed <see cref="ICapabilityRegistry"/> maintaining lock-free in-memory caches
/// for synchronous <see cref="ICapabilityRegistry"/> reads while replicating updates via <c>&lt;P&gt;_CAPABILITIES</c>.
/// </summary>
/// <remarks>
/// The synchronous <see cref="RegisterAgent"/>, <see cref="RegisterSkill"/>, and <see cref="RegisterMcpServer"/>
/// methods update only the local in-memory cache to avoid sync-over-async deadlocks. Use
/// <see cref="PublishAgentAsync"/>, <see cref="PublishSkillAsync"/>, or <see cref="PublishMcpServerAsync"/>
/// to persist and broadcast capability updates across the NATS fleet.
/// </remarks>
public sealed class NatsCapabilityRegistry : ICapabilityRegistry, IAsyncDisposable
{
    private const string AgentPrefix = "agent.";
    private const string SkillPrefix = "skill.";
    private const string McpPrefix = "mcp.";

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;

    private readonly ConcurrentDictionary<string, AgentPackage> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SkillPackage> _skills = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CanonicalMcpServer> _mcpServers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ulong> _lastRevisions = new(StringComparer.Ordinal);

    private readonly Lock _watchGate = new();
    private CancellationTokenSource? _watchCts;
    private Task? _watchTask;

    /// <summary>
    /// Raised when a capability entry is published, updated, or deleted locally or via the live KV watch.
    /// Arguments are <c>(kind, key)</c> where <c>kind</c> is <c>"agent"</c>, <c>"skill"</c>, or <c>"mcp"</c>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "MA0046:Use EventHandler<T> to declare events",
        Justification = "Compact (kind, key) callback signature matches the documented registry contract.")]
    public event Action<string, string>? CapabilityChanged;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsCapabilityRegistry"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="provisioner">Fabric provisioner owning KV context.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for capability packages.</param>
    public NatsCapabilityRegistry(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _connection = connection;
        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
    }

    /// <inheritdoc />
    /// <remarks>Updates only the in-memory cache to avoid sync-over-async deadlocks; call <see cref="PublishAgentAsync"/> to persist to NATS KV.</remarks>
    public void RegisterAgent(AgentPackage agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agents[agent.Slug] = agent;
    }

    /// <inheritdoc />
    /// <remarks>Updates only the in-memory cache to avoid sync-over-async deadlocks; call <see cref="PublishSkillAsync"/> to persist to NATS KV.</remarks>
    public void RegisterSkill(SkillPackage skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        _skills[skill.Name] = skill;
    }

    /// <inheritdoc />
    /// <remarks>Updates only the in-memory cache to avoid sync-over-async deadlocks; call <see cref="PublishMcpServerAsync"/> to persist to NATS KV.</remarks>
    public void RegisterMcpServer(CanonicalMcpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        _mcpServers[server.Name] = server;
    }

    /// <inheritdoc />
    public AgentPackage? GetAgent(string slug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        return _agents.GetValueOrDefault(slug);
    }

    /// <inheritdoc />
    public SkillPackage? GetSkill(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _skills.GetValueOrDefault(name);
    }

    /// <inheritdoc />
    public CanonicalMcpServer? GetMcpServer(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _mcpServers.GetValueOrDefault(name);
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentPackage> ListAgents() =>
        [.. _agents.Values.OrderBy(static a => a.Slug, StringComparer.Ordinal)];

    /// <inheritdoc />
    public IReadOnlyList<SkillPackage> ListSkills() =>
        [.. _skills.Values.OrderBy(static s => s.Name, StringComparer.Ordinal)];

    /// <inheritdoc />
    public IReadOnlyList<CanonicalMcpServer> ListMcpServers() =>
        [.. _mcpServers.Values.OrderBy(static m => m.Name, StringComparer.Ordinal)];

    /// <summary>Persists an <see cref="AgentPackage"/> to <c>&lt;P&gt;_CAPABILITIES</c> and updates the local cache.</summary>
    public async Task PublishAgentAsync(AgentPackage agent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = AgentPrefix + SubjectRegistry.SanitizeToken(agent.Slug);
        byte[] payload = _serializer.Serialize(agent).ToArray();
        ulong revision = await store.PutAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
        if (TryAdvanceRevision(key, revision))
        {
            _agents[agent.Slug] = agent;
            CapabilityChanged?.Invoke("agent", agent.Slug);
        }
    }

    /// <summary>Persists a <see cref="SkillPackage"/> to <c>&lt;P&gt;_CAPABILITIES</c> and updates the local cache.</summary>
    public async Task PublishSkillAsync(SkillPackage skill, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SkillPrefix + SubjectRegistry.SanitizeToken(skill.Name);
        byte[] payload = _serializer.Serialize(skill).ToArray();
        ulong revision = await store.PutAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
        if (TryAdvanceRevision(key, revision))
        {
            _skills[skill.Name] = skill;
            CapabilityChanged?.Invoke("skill", skill.Name);
        }
    }

    /// <summary>Persists a <see cref="CanonicalMcpServer"/> to <c>&lt;P&gt;_CAPABILITIES</c> and updates the local cache.</summary>
    public async Task PublishMcpServerAsync(CanonicalMcpServer server, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = McpPrefix + SubjectRegistry.SanitizeToken(server.Name);
        byte[] payload = _serializer.Serialize(server).ToArray();
        ulong revision = await store.PutAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
        if (TryAdvanceRevision(key, revision))
        {
            _mcpServers[server.Name] = server;
            CapabilityChanged?.Invoke("mcp", server.Name);
        }
    }

    /// <summary>Deletes an agent definition from <c>&lt;P&gt;_CAPABILITIES</c> and removes it from the local cache.</summary>
    public async Task DeleteAgentAsync(string slug, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = AgentPrefix + SubjectRegistry.SanitizeToken(slug);
        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
        _agents.TryRemove(slug, out _);
        CapabilityChanged?.Invoke("agent", slug);
    }

    /// <summary>Deletes a skill definition from <c>&lt;P&gt;_CAPABILITIES</c> and removes it from the local cache.</summary>
    public async Task DeleteSkillAsync(string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SkillPrefix + SubjectRegistry.SanitizeToken(name);
        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
        _skills.TryRemove(name, out _);
        CapabilityChanged?.Invoke("skill", name);
    }

    /// <summary>Deletes an MCP server definition from <c>&lt;P&gt;_CAPABILITIES</c> and removes it from the local cache.</summary>
    public async Task DeleteMcpServerAsync(string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = McpPrefix + SubjectRegistry.SanitizeToken(name);
        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
        _mcpServers.TryRemove(name, out _);
        CapabilityChanged?.Invoke("mcp", name);
    }

    /// <summary>
    /// Hydrates the in-memory capability caches from all existing entries in <c>&lt;P&gt;_CAPABILITIES</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task LoadAllAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        try
        {
            await foreach (string key in store.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
            {
                try
                {
                    NatsKVEntry<byte[]> entry = await store
                        .GetEntryAsync(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                        .ConfigureAwait(false);
                    ApplyEntry(entry, raiseEvent: false);
                }
                catch (NatsKVKeyNotFoundException)
                {
                }
                catch (NatsKVKeyDeletedException)
                {
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            // Bucket is empty.
        }
    }

    /// <summary>
    /// Starts a background watcher subscribing to live updates and deletions in <c>&lt;P&gt;_CAPABILITIES</c>.
    /// </summary>
    /// <param name="ct">Cancellation token stopping the watch loop.</param>
    public async Task StartWatchingAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        using (_watchGate.EnterScope())
        {
            if (_watchTask is not null)
            {
                return;
            }

            _watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken watchToken = _watchCts.Token;
            _watchTask = Task.Run(() => RunWatchLoopAsync(store, watchToken), CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        using (_watchGate.EnterScope())
        {
            cts = _watchCts;
            task = _watchTask;
            _watchCts = null;
            _watchTask = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();
    }

    /// <summary>Gets the underlying NATS connection associated with this registry.</summary>
    internal INatsConnection Connection => _connection;

    private async Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.CapabilitiesBucket, ct).ConfigureAwait(false);

    private async Task RunWatchLoopAsync(INatsKVStore store, CancellationToken ct)
    {
        NatsKVWatchOpts opts = new();
        try
        {
            await foreach (NatsKVEntry<byte[]> entry in store
                .WatchAsync(NatsRawSerializer<byte[]>.Default, opts, ct)
                .ConfigureAwait(false))
            {
                ApplyEntry(entry, raiseEvent: true);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void ApplyEntry(NatsKVEntry<byte[]> entry, bool raiseEvent)
    {
        if (!TryAdvanceRevision(entry.Key, entry.Revision))
        {
            return;
        }

        if (entry.Key.StartsWith(AgentPrefix, StringComparison.Ordinal))
        {
            ApplyAgentEntry(entry, raiseEvent);
        }
        else if (entry.Key.StartsWith(SkillPrefix, StringComparison.Ordinal))
        {
            ApplySkillEntry(entry, raiseEvent);
        }
        else if (entry.Key.StartsWith(McpPrefix, StringComparison.Ordinal))
        {
            ApplyMcpEntry(entry, raiseEvent);
        }
    }

    private bool TryAdvanceRevision(string key, ulong revision)
    {
        if (revision == 0)
        {
            return false;
        }

        while (true)
        {
            if (_lastRevisions.TryGetValue(key, out ulong existing))
            {
                if (revision <= existing)
                {
                    return false;
                }

                if (_lastRevisions.TryUpdate(key, revision, existing))
                {
                    return true;
                }
            }
            else if (_lastRevisions.TryAdd(key, revision))
            {
                return true;
            }
        }
    }

    private void ApplyAgentEntry(NatsKVEntry<byte[]> entry, bool raiseEvent)
    {
        string keySuffix = entry.Key[AgentPrefix.Length..];
        if (entry.Operation == NatsKVOperation.Put && entry.Value is not null)
        {
            AgentPackage agent = _serializer.Deserialize<AgentPackage>(entry.Value);
            _agents[agent.Slug] = agent;
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke("agent", agent.Slug);
            }
        }
        else
        {
            RemoveBySanitizedKey(_agents, keySuffix);
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke("agent", keySuffix);
            }
        }
    }

    private void ApplySkillEntry(NatsKVEntry<byte[]> entry, bool raiseEvent)
    {
        string keySuffix = entry.Key[SkillPrefix.Length..];
        if (entry.Operation == NatsKVOperation.Put && entry.Value is not null)
        {
            SkillPackage skill = _serializer.Deserialize<SkillPackage>(entry.Value);
            _skills[skill.Name] = skill;
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke("skill", skill.Name);
            }
        }
        else
        {
            RemoveBySanitizedKey(_skills, keySuffix);
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke("skill", keySuffix);
            }
        }
    }

    private void ApplyMcpEntry(NatsKVEntry<byte[]> entry, bool raiseEvent)
    {
        string keySuffix = entry.Key[McpPrefix.Length..];
        if (entry.Operation == NatsKVOperation.Put && entry.Value is not null)
        {
            CanonicalMcpServer server = _serializer.Deserialize<CanonicalMcpServer>(entry.Value);
            _mcpServers[server.Name] = server;
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke("mcp", server.Name);
            }
        }
        else
        {
            RemoveBySanitizedKey(_mcpServers, keySuffix);
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke("mcp", keySuffix);
            }
        }
    }

    private static void RemoveBySanitizedKey<T>(ConcurrentDictionary<string, T> cache, string sanitizedKey)
    {
        if (cache.TryRemove(sanitizedKey, out _))
        {
            return;
        }

        foreach (string key in cache.Keys)
        {
            if (string.Equals(SubjectRegistry.SanitizeToken(key), sanitizedKey, StringComparison.Ordinal))
            {
                cache.TryRemove(key, out _);
            }
        }
    }
}
