using System.Text.Json.Serialization;

namespace AgentSdk.Nats.Security;

/// <summary>
/// AOT-safe wire DTO representing the decoded payload of an issued NATS User JWT.
/// </summary>
public sealed record AuthCalloutUserClaims
{
    /// <summary>Gets the JWT ID (<c>jti</c>).</summary>
    [JsonPropertyName("jti")]
    public string? JwtId { get; init; }

    /// <summary>Gets the issuer account or signing-key public NKey (<c>iss</c>).</summary>
    [JsonPropertyName("iss")]
    public string? Issuer { get; init; }

    /// <summary>Gets the user public NKey (<c>sub</c>).</summary>
    [JsonPropertyName("sub")]
    public string? Subject { get; init; }

    /// <summary>Gets the optional human-readable user name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Gets the optional audience (<c>aud</c>).</summary>
    [JsonPropertyName("aud")]
    public string? Audience { get; init; }

    /// <summary>Gets the issued-at Unix timestamp in seconds (<c>iat</c>).</summary>
    [JsonPropertyName("iat")]
    public long? IssuedAt { get; init; }

    /// <summary>Gets the expiration Unix timestamp in seconds (<c>exp</c>).</summary>
    [JsonPropertyName("exp")]
    public long? Expires { get; init; }

    /// <summary>Gets the not-before Unix timestamp in seconds (<c>nbf</c>).</summary>
    [JsonPropertyName("nbf")]
    public long? NotBefore { get; init; }

    /// <summary>Gets the NATS user permissions and limits claims body (<c>nats</c>).</summary>
    [JsonPropertyName("nats")]
    public AuthCalloutUserBody? User { get; init; }

    /// <summary>
    /// Nested <c>nats</c> object inside a NATS User JWT.
    /// </summary>
    public sealed record AuthCalloutUserBody
    {
        /// <summary>Gets the user publish permissions.</summary>
        [JsonPropertyName("pub")]
        public AuthCalloutPermissionRules? Pub { get; init; }

        /// <summary>Gets the user subscribe permissions.</summary>
        [JsonPropertyName("sub")]
        public AuthCalloutPermissionRules? Sub { get; init; }

        /// <summary>Gets the maximum allowed active subscriptions (<c>-1</c> for unlimited).</summary>
        [JsonPropertyName("subs")]
        public long Subs { get; init; } = -1;

        /// <summary>Gets the maximum allowed data bytes (<c>-1</c> for unlimited).</summary>
        [JsonPropertyName("data")]
        public long Data { get; init; } = -1;

        /// <summary>Gets the maximum allowed single payload size in bytes (<c>-1</c> for unlimited).</summary>
        [JsonPropertyName("payload")]
        public long Payload { get; init; } = -1;

        /// <summary>Gets the owning account public key when signed by a scoped signing key.</summary>
        [JsonPropertyName("issuer_account")]
        public string? IssuerAccount { get; init; }

        /// <summary>Gets the NATS JWT claim type (expected <c>"user"</c>).</summary>
        [JsonPropertyName("type")]
        public string? Type { get; init; }

        /// <summary>Gets the NATS JWT claim schema version.</summary>
        [JsonPropertyName("version")]
        public int Version { get; init; }
    }

    /// <summary>
    /// Allow and deny subject lists inside a NATS User JWT permission block.
    /// </summary>
    public sealed record AuthCalloutPermissionRules
    {
        /// <summary>Gets the allowed subject patterns.</summary>
        [JsonPropertyName("allow")]
        public IReadOnlyList<string>? Allow { get; init; }

        /// <summary>Gets the denied subject patterns.</summary>
        [JsonPropertyName("deny")]
        public IReadOnlyList<string>? Deny { get; init; }
    }
}
