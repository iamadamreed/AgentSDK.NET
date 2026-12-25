using System.Text.Json.Serialization;

namespace AgentSdk.Nats.Security;

/// <summary>
/// AOT-safe wire DTO representing the decoded payload of a NATS Auth Callout request JWT
/// received on <c>$SYS.REQ.USER.AUTH</c>.
/// </summary>
public sealed record AuthCalloutRequestClaims
{
    /// <summary>Gets the JWT ID (<c>jti</c>).</summary>
    [JsonPropertyName("jti")]
    public string? JwtId { get; init; }

    /// <summary>Gets the issuer server public NKey (<c>iss</c>).</summary>
    [JsonPropertyName("iss")]
    public string? Issuer { get; init; }

    /// <summary>Gets the JWT subject (<c>sub</c>).</summary>
    [JsonPropertyName("sub")]
    public string? Subject { get; init; }

    /// <summary>Gets the optional JWT audience (<c>aud</c>).</summary>
    [JsonPropertyName("aud")]
    public string? Audience { get; init; }

    /// <summary>Gets the issued-at Unix timestamp in seconds (<c>iat</c>).</summary>
    [JsonPropertyName("iat")]
    public long? IssuedAt { get; init; }

    /// <summary>Gets the optional expiration Unix timestamp in seconds (<c>exp</c>).</summary>
    [JsonPropertyName("exp")]
    public long? Expires { get; init; }

    /// <summary>Gets the NATS-specific authorization request claims body (<c>nats</c>).</summary>
    [JsonPropertyName("nats")]
    public AuthCalloutRequestBody? AuthorizationRequest { get; init; }

    /// <summary>
    /// Nested <c>nats</c> object inside an Auth Callout request JWT.
    /// </summary>
    public sealed record AuthCalloutRequestBody
    {
        /// <summary>Gets the originating NATS server identity metadata.</summary>
        [JsonPropertyName("server_id")]
        public AuthCalloutServerId? NatsServer { get; init; }

        /// <summary>Gets the ephemeral user public NKey to bind into the issued user JWT.</summary>
        [JsonPropertyName("user_nkey")]
        public string? UserNKey { get; init; }

        /// <summary>Gets metadata describing the connecting client.</summary>
        [JsonPropertyName("client_info")]
        public AuthCalloutClientInfo? ClientInfo { get; init; }

        /// <summary>Gets the raw connection options supplied by the client.</summary>
        [JsonPropertyName("connect_opts")]
        public AuthCalloutConnectOptions? ConnectOptions { get; init; }

        /// <summary>Gets the optional server-generated request nonce.</summary>
        [JsonPropertyName("request_nonce")]
        public string? RequestNonce { get; init; }

        /// <summary>Gets the NATS JWT claim type (expected <c>"authorization_request"</c>).</summary>
        [JsonPropertyName("type")]
        public string? Type { get; init; }

        /// <summary>Gets the NATS JWT claim schema version.</summary>
        [JsonPropertyName("version")]
        public int Version { get; init; }
    }

    /// <summary>
    /// Originating NATS server identity within an Auth Callout request.
    /// </summary>
    public sealed record AuthCalloutServerId
    {
        /// <summary>Gets the server public NKey identifier.</summary>
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        /// <summary>Gets the configured server name.</summary>
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        /// <summary>Gets the server host address, if populated.</summary>
        [JsonPropertyName("host")]
        public string? Host { get; init; }

        /// <summary>Gets the server cluster name, if populated.</summary>
        [JsonPropertyName("cluster")]
        public string? Cluster { get; init; }

        /// <summary>Gets the server version string, if populated.</summary>
        [JsonPropertyName("version")]
        public string? Version { get; init; }

        /// <summary>Gets the server curve XKey public key used for sealed callout exchanges.</summary>
        [JsonPropertyName("xkey")]
        public string? XKey { get; init; }
    }

    /// <summary>
    /// Connecting client metadata within an Auth Callout request.
    /// </summary>
    public sealed record AuthCalloutClientInfo
    {
        /// <summary>Gets the numeric client connection ID.</summary>
        [JsonPropertyName("id")]
        public ulong Id { get; init; }

        /// <summary>Gets the client user field, if populated.</summary>
        [JsonPropertyName("user")]
        public string? User { get; init; }

        /// <summary>Gets the client name field, if populated.</summary>
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        /// <summary>Gets the client host address, if populated.</summary>
        [JsonPropertyName("host")]
        public string? Host { get; init; }

        /// <summary>Gets the client kind string, if populated.</summary>
        [JsonPropertyName("kind")]
        public string? Kind { get; init; }

        /// <summary>Gets the client type string, if populated.</summary>
        [JsonPropertyName("type")]
        public string? Type { get; init; }
    }
}
