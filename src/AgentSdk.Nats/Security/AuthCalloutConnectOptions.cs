using System.Text.Json.Serialization;

namespace AgentSdk.Nats.Security;

/// <summary>
/// AOT-safe wire DTO for the <c>connect_opts</c> payload inside a NATS Auth Callout request JWT.
/// </summary>
public sealed record AuthCalloutConnectOptions
{
    /// <summary>Gets the client-presented JWT, if any.</summary>
    [JsonPropertyName("jwt")]
    public string? Jwt { get; init; }

    /// <summary>Gets the client-presented NKey public key, if any.</summary>
    [JsonPropertyName("nkey")]
    public string? NKey { get; init; }

    /// <summary>Gets the client signature over the server nonce, if any.</summary>
    [JsonPropertyName("sig")]
    public string? SignedNonce { get; init; }

    /// <summary>Gets the client-presented authorization token, if any.</summary>
    [JsonPropertyName("auth_token")]
    public string? Token { get; init; }

    /// <summary>Gets the client-presented username, if any.</summary>
    [JsonPropertyName("user")]
    public string? Username { get; init; }

    /// <summary>Gets the client-presented password, if any.</summary>
    [JsonPropertyName("pass")]
    public string? Password { get; init; }

    /// <summary>Gets the optional client connection name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Gets the client SDK language identifier.</summary>
    [JsonPropertyName("lang")]
    public string? Lang { get; init; }

    /// <summary>Gets the client SDK version string.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; init; }

    /// <summary>Gets the NATS protocol version reported by the client.</summary>
    [JsonPropertyName("protocol")]
    public int Protocol { get; init; }
}
