namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Binds a secret payload to an environment variable delivered securely to a child process.
/// </summary>
/// <param name="Name">Logical credential name for diagnostics.</param>
/// <param name="TargetEnvVar">Target environment variable name exposed to the child process.</param>
/// <param name="Mode">Secret delivery mechanism.</param>
/// <param name="SecretBytes">Raw UTF-8 secret bytes (never logged).</param>
public sealed record CredentialBinding(
    string Name,
    string TargetEnvVar,
    CredentialDeliveryMode Mode,
    ReadOnlyMemory<byte> SecretBytes);
