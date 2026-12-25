using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentSdk.Nats.Services;

/// <summary>
/// Live worker telemetry snapshot emitted inside <c>$SRV.STATS</c> <c>data</c> payloads
/// by <see cref="NatsWorkerMicroService"/>.
/// </summary>
public sealed record WorkerMicroStats
{
    /// <summary>Gets the number of currently active execution slots on the worker.</summary>
    [JsonPropertyName("active_slots")]
    public int ActiveSlots { get; init; }

    /// <summary>Gets the number of sessions currently owned by the worker.</summary>
    [JsonPropertyName("owned_sessions")]
    public int OwnedSessions { get; init; }

    /// <summary>Gets a value indicating whether the worker is draining and refusing new work.</summary>
    [JsonPropertyName("draining")]
    public bool Draining { get; init; }

    /// <summary>Gets the number of open crash-loop or provider circuit breakers on the worker.</summary>
    [JsonPropertyName("open_circuits")]
    public int OpenCircuits { get; init; }

    /// <summary>Gets the normalized host operating system identifier (for example <c>linux</c>, <c>macos</c>, <c>windows</c>).</summary>
    [JsonPropertyName("os")]
    public string Os { get; init; } = string.Empty;

    /// <summary>Gets the list of supported harness provider identifiers.</summary>
    [JsonPropertyName("providers")]
    public IReadOnlyList<string> Providers { get; init; } = [];

    /// <summary>Gets the list of installed toolchain identifiers advertised by the worker.</summary>
    [JsonPropertyName("toolchains")]
    public IReadOnlyList<string> Toolchains { get; init; } = [];

    /// <summary>
    /// Converts this stats snapshot into a NativeAOT-safe <see cref="JsonObject"/> using snake_case wire keys.
    /// </summary>
    /// <returns>The serialized JSON object representation.</returns>
    public JsonObject ToJsonObject()
    {
        JsonArray providersArray = new();
        foreach (string provider in Providers)
        {
            providersArray.Add((JsonNode?)JsonValue.Create(provider));
        }

        JsonArray toolchainsArray = new();
        foreach (string toolchain in Toolchains)
        {
            toolchainsArray.Add((JsonNode?)JsonValue.Create(toolchain));
        }

        return new JsonObject
        {
            ["active_slots"] = ActiveSlots,
            ["owned_sessions"] = OwnedSessions,
            ["draining"] = Draining,
            ["open_circuits"] = OpenCircuits,
            ["os"] = Os,
            ["providers"] = providersArray,
            ["toolchains"] = toolchainsArray,
        };
    }

    /// <summary>
    /// Parses a <see cref="WorkerMicroStats"/> snapshot from a <see cref="JsonNode"/> without reflection.
    /// </summary>
    /// <param name="node">JSON node returned in <c>$SRV.STATS</c> <c>data</c>.</param>
    /// <returns>The parsed stats snapshot.</returns>
    public static WorkerMicroStats FromJsonNode(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return new WorkerMicroStats();
        }

        return new WorkerMicroStats
        {
            ActiveSlots = obj["active_slots"]?.GetValue<int>() ?? 0,
            OwnedSessions = obj["owned_sessions"]?.GetValue<int>() ?? 0,
            Draining = obj["draining"]?.GetValue<bool>() ?? false,
            OpenCircuits = obj["open_circuits"]?.GetValue<int>() ?? 0,
            Os = obj["os"]?.GetValue<string>() ?? string.Empty,
            Providers = ReadStringArray(obj["providers"]),
            Toolchains = ReadStringArray(obj["toolchains"]),
        };
    }

    private static string[] ReadStringArray(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0)
        {
            return [];
        }

        List<string> items = new(arr.Count);
        foreach (JsonNode? entry in arr)
        {
            if (entry is not null)
            {
                items.Add(entry.GetValue<string>());
            }
        }

        return items.ToArray();
    }
}
