using System.Collections.Concurrent;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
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

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;

    private readonly ConcurrentDictionary<string, AgentPackage> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SkillPackage> _skills = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CanonicalMcpServer> _mcpServers = new(StringComparer.Ordinal);
    private readonly RevisionTracker _revisions = new();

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

        Connection = connection;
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
    public Task PublishAgentAsync(AgentPackage agent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return PublishAsync(AgentPrefix, "agent", agent.Slug, agent, _agents, ct);
    }

    /// <summary>Persists a <see cref="SkillPackage"/> to <c>&lt;P&gt;_CAPABILITIES</c> and updates the local cache.</summary>
    public Task PublishSkillAsync(SkillPackage skill, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        return PublishAsync(SkillPrefix, "skill", skill.Name, skill, _skills, ct);
    }

    /// <summary>Persists a <see cref="CanonicalMcpServer"/> to <c>&lt;P&gt;_CAPABILITIES</c> and updates the local cache.</summary>
    public Task PublishMcpServerAsync(CanonicalMcpServer server, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        return PublishAsync(McpPrefix, "mcp", server.Name, server, _mcpServers, ct);
    }

    /// <summary>Deletes an agent definition from <c>&lt;P&gt;_CAPABILITIES</c> and removes it from the local cache.</summary>
    public Task DeleteAgentAsync(string slug, CancellationToken ct = default) =>
        DeleteAsync(AgentPrefix, "agent", slug, _agents, ct);

    /// <summary>Deletes a skill definition from <c>&lt;P&gt;_CAPABILITIES</c> and removes it from the local cache.</summary>
    public Task DeleteSkillAsync(string name, CancellationToken ct = default) =>
        DeleteAsync(SkillPrefix, "skill", name, _skills, ct);

    /// <summary>Deletes an MCP server definition from <c>&lt;P&gt;_CAPABILITIES</c> and removes it from the local cache.</summary>
    public Task DeleteMcpServerAsync(string name, CancellationToken ct = default) =>
        DeleteAsync(McpPrefix, "mcp", name, _mcpServers, ct);

    /// <summary>
    /// Hydrates the in-memory capability caches from all existing entries in <c>&lt;P&gt;_CAPABILITIES</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task LoadAllAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        await NatsKvScanHelper
            .ScanAsync(store, entry => ApplyEntry(entry, raiseEvent: false), filters: null, ct)
            .ConfigureAwait(false);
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
            _watchTask = BackgroundTaskRunner.RunDetached(
                () => NatsKvWatchRunner.RunAsync(
                    store,
                    (entry, _) =>
                    {
                        ApplyEntry(entry, raiseEvent: true);
                        return ValueTask.CompletedTask;
                    },
                    filters: null,
                    onRehydrate: LoadAllAsync,
                    watchToken));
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
#pragma warning disable VSTHRD003 // Awaiting our own background watch task during disposal.
                await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();
    }

    /// <summary>Gets the underlying NATS connection associated with this registry.</summary>
    internal INatsConnection Connection { get; }

    private Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        _provisioner.GetKvStoreAsync(_subjects.CapabilitiesBucket, ct);

    private async Task PublishAsync<T>(
        string prefix,
        string kind,
        string name,
        T value,
        ConcurrentDictionary<string, T> cache,
        CancellationToken ct)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = prefix + SubjectRegistry.SanitizeToken(name);
        ReadOnlyMemory<byte> payload = _serializer.Serialize(value);
        ulong revision = await store.PutAsync(key, payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct).ConfigureAwait(false);
        if (_revisions.TryAdvance(key, revision))
        {
            cache[name] = value;
            CapabilityChanged?.Invoke(kind, name);
        }
    }

    private async Task DeleteAsync<T>(
        string prefix,
        string kind,
        string name,
        ConcurrentDictionary<string, T> cache,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = prefix + SubjectRegistry.SanitizeToken(name);
        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
        cache.TryRemove(name, out _);
        CapabilityChanged?.Invoke(kind, name);
    }

    private void ApplyEntry(NatsKVEntry<ReadOnlyMemory<byte>> entry, bool raiseEvent)
    {
        if (!_revisions.TryAdvance(entry.Key, entry.Revision))
        {
            return;
        }

        if (entry.Key.StartsWith(AgentPrefix, StringComparison.Ordinal))
        {
            ApplyEntry(entry, AgentPrefix, "agent", _agents, static a => a.Slug, raiseEvent);
        }
        else if (entry.Key.StartsWith(SkillPrefix, StringComparison.Ordinal))
        {
            ApplyEntry(entry, SkillPrefix, "skill", _skills, static s => s.Name, raiseEvent);
        }
        else if (entry.Key.StartsWith(McpPrefix, StringComparison.Ordinal))
        {
            ApplyEntry(entry, McpPrefix, "mcp", _mcpServers, static m => m.Name, raiseEvent);
        }
    }

    private void ApplyEntry<T>(
        NatsKVEntry<ReadOnlyMemory<byte>> entry,
        string prefix,
        string kind,
        ConcurrentDictionary<string, T> cache,
        Func<T, string> keySelector,
        bool raiseEvent)
    {
        string keySuffix = entry.Key[prefix.Length..];
        if (entry.Operation == NatsKVOperation.Put && !entry.Value.IsEmpty)
        {
            T item = _serializer.Deserialize<T>(entry.Value.Span);
            string itemKey = keySelector(item);
            cache[itemKey] = item;
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke(kind, itemKey);
            }
        }
        else
        {
            RemoveBySanitizedKey(cache, keySuffix);
            if (raiseEvent)
            {
                CapabilityChanged?.Invoke(kind, keySuffix);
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
