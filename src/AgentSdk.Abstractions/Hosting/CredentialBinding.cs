namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Binds a secret payload to an environment variable delivered securely to a child process.
/// </summary>
/// <remarks>
/// When <paramref name="Mode"/> is <see cref="CredentialDeliveryMode.FileDescriptor"/>, hosts that do not pass raw file
/// descriptors may fall back to a restricted <c>0600</c> file path exposed through <paramref name="TargetEnvVar"/>.
/// </remarks>
/// <param name="Name">Logical credential name for diagnostics.</param>
/// <param name="TargetEnvVar">Target environment variable name exposed to the child process.</param>
/// <param name="Mode">Secret delivery mechanism.</param>
/// <param name="SecretBytes">Raw UTF-8 secret bytes (never logged).</param>
public sealed record CredentialBinding(
    string Name,
    string TargetEnvVar,
    CredentialDeliveryMode Mode,
    ReadOnlyMemory<byte> SecretBytes)
{
    /// <summary>Gets an optional fallback environment variable name used when raw value delivery is required.</summary>
    public string? FallbackValueEnvVar { get; init; }
}
