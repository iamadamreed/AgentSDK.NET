using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// JSON-serializable credential binding written into <c>holder-spec.json</c> with restricted permissions.
/// </summary>
internal sealed record HolderCredentialSpec
{
    public required string Name { get; init; }

    public required string TargetEnvVar { get; init; }

    public required CredentialDeliveryMode Mode { get; init; }

    public required string SecretBase64 { get; init; }

    public string? FallbackValueEnvVar { get; init; }
}
