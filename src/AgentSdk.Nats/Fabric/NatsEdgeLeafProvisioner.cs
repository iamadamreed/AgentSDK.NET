using System.Text;
using AgentSdk.Abstractions.Errors;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Edge leaf-node provisioning helper configuring isolated <c>JetStreamDomain</c> leaf mirrors
/// for <c>&lt;P&gt;_CAPABILITIES</c>, leaf-scoped <c>&lt;P&gt;_ARTIFACTS</c> object-store streams,
/// ADR-60 <c>WorkQueue</c> mirrors/sources, and server-side canary subject mappings without
/// recreating primary hub streams.
/// </summary>
public sealed class NatsEdgeLeafProvisioner
{
    private const long DefaultKvMaxBytes = 256L * 1024L * 1024L;
    private const int DefaultKvMaxValueSize = 4 * 1024 * 1024;
    private const long DefaultArtifactMaxBytes = 2L * 1024L * 1024L * 1024L;
    private const long DefaultWorkQueueMaxBytes = 1024L * 1024L * 1024L;
    private const int DefaultMaxMsgSize = 8 * 1024 * 1024;

    private readonly NatsFabricOptions _options;
    private readonly SubjectRegistry _subjects;
    private readonly EdgeLeafOptions _leafOptions;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsEdgeLeafProvisioner"/>.
    /// </summary>
    /// <param name="options">Base fabric options for the leaf connection.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="leafOptions">Edge leaf topology and mirroring options.</param>
    public NatsEdgeLeafProvisioner(
        NatsFabricOptions options,
        SubjectRegistry subjects,
        EdgeLeafOptions leafOptions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(leafOptions);

        ValidateOptions(options, leafOptions);
        _options = options;
        _subjects = subjects;
        _leafOptions = leafOptions;
    }

    /// <summary>Gets a value indicating whether primary hub stream creation is skipped on this edge node.</summary>
    public bool SkipPrimaryStreamCreation => _leafOptions.SkipPrimaryStreamCreation;

    /// <summary>Gets the effective leaf-scoped Object Store bucket name (<c>&lt;P&gt;_ARTIFACTS_&lt;NODE&gt;</c>).</summary>
    public string EffectiveArtifactsBucket =>
        $"{_subjects.ArtifactsBucket}_{SubjectRegistry.SanitizeToken(_leafOptions.LeafNodeId.Trim())}";

    /// <summary>Gets the effective leaf-scoped Object Store backing stream name.</summary>
    public string EffectiveArtifactsStreamName => $"OBJ_{EffectiveArtifactsBucket}";

    /// <summary>Gets the effective leaf-scoped KV mirror bucket name for <c>&lt;P&gt;_CAPABILITIES</c>.</summary>
    public string EffectiveCapabilitiesBucket => _leafOptions.ScopeCapabilitiesBucketName
        ? $"{_subjects.CapabilitiesBucket}_{SubjectRegistry.SanitizeToken(_leafOptions.LeafNodeId.Trim())}"
        : _subjects.CapabilitiesBucket;

    /// <summary>Gets the effective leaf-scoped ADR-60 work-queue stream name.</summary>
    public string EffectiveWorkQueueStreamName =>
        $"{_subjects.WorkQueueStream}_{SubjectRegistry.SanitizeToken(_leafOptions.LeafNodeId.Trim())}";

    /// <summary>
    /// Builds a read-only JetStream KV mirror configuration referencing the hub <c>&lt;P&gt;_CAPABILITIES</c> bucket.
    /// </summary>
    public NatsKVConfig BuildCapabilitiesMirrorKvConfig()
    {
        StreamSpec.ValidateReplicas(_options.Replicas);
        long maxBytes = _options.Storage == StreamStorage.Memory ? FabricLimits.Unlimited : DefaultKvMaxBytes;

        return new NatsKVConfig(EffectiveCapabilitiesBucket)
        {
            History = 10,
            MaxValueSize = DefaultKvMaxValueSize,
            MaxBytes = maxBytes,
            MaxAge = TimeSpan.Zero,
            Storage = _options.Storage == StreamStorage.Memory ? NatsKVStorageType.Memory : NatsKVStorageType.File,
            NumberOfReplicas = _options.Replicas,
            Mirror = CreateHubSource($"KV_{_subjects.CapabilitiesBucket}", filterSubject: null, transforms: null),
        };
    }

    /// <summary>
    /// Builds a leaf-scoped JetStream stream mirror configuration for the hub <c>&lt;P&gt;_ARTIFACTS</c>
    /// Object Store backing stream, preventing hub/leaf shadow-copy corruption.
    /// </summary>
    public StreamConfig BuildArtifactsMirrorStreamConfig()
    {
        StreamSpec.ValidateReplicas(_options.Replicas);
        long maxBytes = _options.Storage == StreamStorage.Memory ? FabricLimits.Unlimited : DefaultArtifactMaxBytes;

        return new StreamConfig
        {
            Name = EffectiveArtifactsStreamName,
            Storage = ToStorage(_options.Storage),
            Retention = StreamConfigRetention.Limits,
            Discard = StreamConfigDiscard.Old,
            MaxBytes = maxBytes,
            MaxMsgs = FabricLimits.Unlimited,
            MaxMsgSize = DefaultMaxMsgSize,
            NumReplicas = _options.Replicas,
            AllowDirect = true,
            MirrorDirect = true,
            Mirror = CreateHubSource($"OBJ_{_subjects.ArtifactsBucket}", filterSubject: null, transforms: null),
        };
    }

    /// <summary>
    /// Builds an ADR-60 <c>WorkQueue</c> stream mirror configuration referencing the hub <c>&lt;P&gt;_FX</c> stream.
    /// </summary>
    /// <param name="filterSubject">Optional subject filter limiting mirrored work-queue items.</param>
    public StreamConfig BuildWorkQueueMirrorStreamConfig(string? filterSubject = null)
    {
        StreamSpec.ValidateReplicas(_options.Replicas);
        long maxBytes = _options.Storage == StreamStorage.Memory ? FabricLimits.Unlimited : DefaultWorkQueueMaxBytes;

        return new StreamConfig
        {
            Name = EffectiveWorkQueueStreamName,
            Storage = ToStorage(_options.Storage),
            Retention = StreamConfigRetention.Workqueue,
            Discard = StreamConfigDiscard.New,
            MaxBytes = maxBytes,
            MaxMsgs = FabricLimits.Unlimited,
            MaxMsgSize = DefaultMaxMsgSize,
            NumReplicas = _options.Replicas,
            AllowDirect = true,
            MirrorDirect = true,
            Mirror = CreateHubSource(_subjects.WorkQueueStream, filterSubject, transforms: null),
        };
    }

    /// <summary>
    /// Builds an ADR-60 <c>WorkQueue</c> sourcing stream configuration pulling selected hub
    /// <c>&lt;P&gt;_FX</c> subjects onto this edge leaf node with optional subject transforms.
    /// </summary>
    /// <param name="filterSubjects">Non-empty list of hub work-queue subject filters to source.</param>
    /// <param name="subjectTransforms">Optional transforms applied to sourced messages.</param>
    public StreamConfig BuildWorkQueueSourceStreamConfig(
        IReadOnlyList<string> filterSubjects,
        IReadOnlyList<SubjectTransform>? subjectTransforms = null)
    {
        ArgumentNullException.ThrowIfNull(filterSubjects);
        if (filterSubjects.Count == 0 || filterSubjects.Any(static s => string.IsNullOrWhiteSpace(s)))
        {
            throw new ArgumentException("At least one non-empty filter subject is required.", nameof(filterSubjects));
        }

        StreamSpec.ValidateReplicas(_options.Replicas);
        long maxBytes = _options.Storage == StreamStorage.Memory ? FabricLimits.Unlimited : DefaultWorkQueueMaxBytes;
        List<StreamSource> sources = new(filterSubjects.Count);
        foreach (string filter in filterSubjects)
        {
            sources.Add(CreateHubSource(_subjects.WorkQueueStream, filter, subjectTransforms));
        }

        return new StreamConfig
        {
            Name = EffectiveWorkQueueStreamName,
            Storage = ToStorage(_options.Storage),
            Retention = StreamConfigRetention.Workqueue,
            Discard = StreamConfigDiscard.New,
            MaxBytes = maxBytes,
            MaxMsgs = FabricLimits.Unlimited,
            MaxMsgSize = DefaultMaxMsgSize,
            NumReplicas = _options.Replicas,
            AllowDirect = true,
            Sources = sources,
        };
    }

    /// <summary>
    /// Provisions edge leaf mirrors on <paramref name="connection"/> using the configured
    /// <c>JetStreamDomain</c>/<c>JsApiPrefix</c> while honoring <see cref="SkipPrimaryStreamCreation"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection to the edge leaf node.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ProvisionEdgeAsync(INatsConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        NatsJSContext js = CreateEdgeJetStreamContext(connection);
        NatsKVContext kv = new(js);

        if (!SkipPrimaryStreamCreation)
        {
            NatsFabricProvisioner primary = new(connection, _options, _subjects);
            await primary.ProvisionAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await kv.CreateOrUpdateStoreAsync(BuildCapabilitiesMirrorKvConfig(), ct).ConfigureAwait(false);
            await js.CreateOrUpdateStreamAsync(BuildArtifactsMirrorStreamConfig(), ct).ConfigureAwait(false);

            if (_leafOptions.MirrorWorkQueue)
            {
                StreamConfig wqConfig = _leafOptions.WorkQueueSourceFilters is { Count: > 0 } filters
                    ? BuildWorkQueueSourceStreamConfig(filters)
                    : BuildWorkQueueMirrorStreamConfig(_leafOptions.WorkQueueMirrorFilter);
                await js.CreateOrUpdateStreamAsync(wqConfig, ct).ConfigureAwait(false);
            }
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException($"Failed to provision edge leaf mirrors: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Generates weighted server-side canary subject mappings splitting traffic between baseline
    /// and canary subject prefixes.
    /// </summary>
    /// <param name="canarySubjectPrefix">Destination prefix for canary traffic (e.g., <c>"canary"</c>).</param>
    /// <param name="canaryPercent">Percentage of traffic routed to canary (<c>0..100</c>).</param>
    /// <param name="subjects">Non-empty list of source subjects to split.</param>
    public static IReadOnlyList<CanarySubjectMapping> BuildCanaryMappings(
        string canarySubjectPrefix,
        int canaryPercent,
        IReadOnlyList<string> subjects)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canarySubjectPrefix);
        ArgumentNullException.ThrowIfNull(subjects);
        if (canaryPercent is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(canaryPercent), canaryPercent, "Canary percentage must be between 0 and 100.");
        }

        if (subjects.Count == 0 || subjects.Any(static s => string.IsNullOrWhiteSpace(s)))
        {
            throw new ArgumentException("At least one non-empty subject is required.", nameof(subjects));
        }

        string prefix = canarySubjectPrefix.Trim().TrimEnd('.');
        int baselinePercent = 100 - canaryPercent;
        List<CanarySubjectMapping> mappings = new(subjects.Count);

        foreach (string rawSubject in subjects)
        {
            string subject = rawSubject.Trim();
            List<WeightedMappingTarget> targets = new(2);
            if (baselinePercent > 0)
            {
                targets.Add(new WeightedMappingTarget(subject, baselinePercent));
            }

            if (canaryPercent > 0)
            {
                targets.Add(new WeightedMappingTarget($"{prefix}.{subject}", canaryPercent));
            }

            mappings.Add(new CanarySubjectMapping(subject, targets));
        }

        return mappings;
    }

    /// <summary>
    /// Formats a list of <see cref="CanarySubjectMapping"/> entries into a NATS server
    /// <c>mappings { ... }</c> configuration block.
    /// </summary>
    /// <param name="mappings">Weighted canary subject mappings to render.</param>
    public static string FormatMappingsConfig(IReadOnlyList<CanarySubjectMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(mappings);

        StringBuilder builder = new();
        builder.AppendLine("mappings {");
        foreach (CanarySubjectMapping mapping in mappings)
        {
            builder.Append("  \"").Append(mapping.SourceSubject).AppendLine("\": [");
            foreach (WeightedMappingTarget target in mapping.Targets)
            {
                builder.Append("    { destination: \"")
                    .Append(target.DestinationSubject)
                    .Append("\", weight: ")
                    .Append(target.WeightPercent)
                    .AppendLine("% }");
            }

            builder.AppendLine("  ]");
        }

        builder.Append('}');
        return builder.ToString();
    }

    /// <summary>
    /// Generates an edge leaf-node NATS server configuration snippet with recommended
    /// intermittent-link settings (<c>compression: off</c>, <c>write_deadline: "120s"</c>,
    /// <c>ping_interval: "15s"</c>).
    /// </summary>
    /// <param name="canaryMappings">Optional canary subject mappings to embed.</param>
    public string BuildLeafServerConfigSnippet(IReadOnlyList<CanarySubjectMapping>? canaryMappings = null)
    {
        string domain = string.IsNullOrWhiteSpace(_options.JetStreamDomain)
            ? $"edge_{SubjectRegistry.SanitizeToken(_leafOptions.LeafNodeId.Trim())}"
            : _options.JetStreamDomain.Trim();

        StringBuilder builder = new();
        builder.AppendLine("jetstream {");
        builder.Append("  domain: \"").Append(domain).AppendLine("\"");
        builder.AppendLine("}");
        builder.AppendLine("write_deadline: \"120s\"");
        builder.AppendLine("ping_interval: \"15s\"");
        builder.AppendLine("leafnodes {");
        builder.AppendLine("  compression: off");
        builder.AppendLine("}");

        if (canaryMappings is { Count: > 0 })
        {
            builder.AppendLine(FormatMappingsConfig(canaryMappings));
        }

        return builder.ToString();
    }

    private static void ValidateOptions(NatsFabricOptions options, EdgeLeafOptions leafOptions)
    {
        if (string.IsNullOrWhiteSpace(leafOptions.LeafNodeId))
        {
            throw new ArgumentException("EdgeLeafOptions.LeafNodeId must not be null or whitespace.", nameof(leafOptions));
        }

        if (!string.IsNullOrWhiteSpace(options.JetStreamDomain) && !string.IsNullOrWhiteSpace(options.JsApiPrefix))
        {
            throw new InvalidOperationException(
                "NatsFabricOptions.JetStreamDomain and NatsFabricOptions.JsApiPrefix cannot both be specified.");
        }

        if (!string.IsNullOrWhiteSpace(leafOptions.HubDomain) && !string.IsNullOrWhiteSpace(leafOptions.HubJsApiPrefix))
        {
            throw new InvalidOperationException(
                "EdgeLeafOptions.HubDomain and EdgeLeafOptions.HubJsApiPrefix cannot both be specified.");
        }
    }

    private StreamSource CreateHubSource(
        string name,
        string? filterSubject,
        IReadOnlyList<SubjectTransform>? transforms)
    {
        StreamSource source = new()
        {
            Name = name,
            FilterSubject = string.IsNullOrWhiteSpace(filterSubject) ? null : filterSubject.Trim(),
            SubjectTransforms = transforms is { Count: > 0 } ? [.. transforms] : null,
        };

        if (!string.IsNullOrWhiteSpace(_leafOptions.HubDomain))
        {
            source.Domain = _leafOptions.HubDomain.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(_leafOptions.HubJsApiPrefix))
        {
            string apiPrefix = _leafOptions.HubJsApiPrefix.Trim().TrimEnd('.');
            source.External = new ExternalStreamSource
            {
                Api = apiPrefix,
                Deliver = $"$JS.{SubjectRegistry.SanitizeToken(_leafOptions.LeafNodeId.Trim())}.DELIVER",
            };
        }

        return source;
    }

    private NatsJSContext CreateEdgeJetStreamContext(INatsConnection connection)
    {
        string? domain = string.IsNullOrWhiteSpace(_options.JetStreamDomain) ? null : _options.JetStreamDomain.Trim();
        string? apiPrefix = string.IsNullOrWhiteSpace(_options.JsApiPrefix) ? null : _options.JsApiPrefix.Trim();

        if (domain is null && apiPrefix is null)
        {
            return new NatsJSContext(connection);
        }

        return new NatsJSContext(connection, new NatsJSOpts(connection.Opts, apiPrefix: apiPrefix, domain: domain));
    }

    private static StreamConfigStorage ToStorage(StreamStorage storage) =>
        storage == StreamStorage.Memory ? StreamConfigStorage.Memory : StreamConfigStorage.File;

    /// <summary>
    /// Configuration controlling edge leaf-node mirroring, domain references, and skip-primary behavior.
    /// </summary>
    public sealed record EdgeLeafOptions
    {
        /// <summary>Gets the unique identifier for this edge leaf node.</summary>
        public required string LeafNodeId { get; init; }

        /// <summary>Gets the optional hub JetStream domain name (mutually exclusive with <see cref="HubJsApiPrefix"/>).</summary>
        public string? HubDomain { get; init; }

        /// <summary>Gets the optional hub JetStream API prefix (mutually exclusive with <see cref="HubDomain"/>).</summary>
        public string? HubJsApiPrefix { get; init; }

        /// <summary>Gets a value indicating whether primary hub stream creation is skipped on the leaf node.</summary>
        public bool SkipPrimaryStreamCreation { get; init; } = true;

        /// <summary>Gets a value indicating whether the leaf capabilities KV bucket name is suffixed with <see cref="LeafNodeId"/>.</summary>
        public bool ScopeCapabilitiesBucketName { get; init; }

        /// <summary>Gets a value indicating whether an ADR-60 <c>WorkQueue</c> mirror/source stream is provisioned.</summary>
        public bool MirrorWorkQueue { get; init; }

        /// <summary>Gets an optional single filter subject when mirroring the hub work-queue stream.</summary>
        public string? WorkQueueMirrorFilter { get; init; }

        /// <summary>Gets optional source filter subjects to switch ADR-60 work-queue replication to source mode.</summary>
        public IReadOnlyList<string>? WorkQueueSourceFilters { get; init; }
    }

    /// <summary>A weighted destination target within a NATS server-side subject mapping.</summary>
    /// <param name="DestinationSubject">Target destination subject.</param>
    /// <param name="WeightPercent">Traffic share percentage (<c>1..100</c>).</param>
    public sealed record WeightedMappingTarget(string DestinationSubject, int WeightPercent);

    /// <summary>Server-side weighted subject mapping entry for canary traffic splitting.</summary>
    /// <param name="SourceSubject">Incoming source subject pattern.</param>
    /// <param name="Targets">Weighted destination targets summing to 100%.</param>
    public sealed record CanarySubjectMapping(
        string SourceSubject,
        IReadOnlyList<WeightedMappingTarget> Targets);
}
