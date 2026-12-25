namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Describes an egress credential-swap rule allowing a host proxy to inject a real credential header
/// strictly for an allowlisted host while sandboxed agents hold only an opaque placeholder token.
/// </summary>
/// <param name="AllowedHost">Exact hostname or leading-dot domain suffix permitted to receive the header.</param>
/// <param name="HeaderName">HTTP header name injected on outbound requests (for example <c>"Authorization"</c>).</param>
/// <param name="PlaceholderToken">Opaque placeholder token expected from the sandboxed client before swapping.</param>
/// <param name="CredentialRef">Logical credential reference resolved strictly inside the host proxy process.</param>
/// <param name="HeaderPrefix">Optional prefix prepended to the resolved secret (for example <c>"Bearer "</c>).</param>
public sealed record EgressCredentialSwapRule(
    string AllowedHost,
    string HeaderName,
    string PlaceholderToken,
    string CredentialRef,
    string? HeaderPrefix = null);
