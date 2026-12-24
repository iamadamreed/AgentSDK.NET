namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Reports the result of probing whether a sandbox backend is usable on the current host.
/// </summary>
/// <param name="IsAvailable">A value indicating whether sandbox isolation is available.</param>
/// <param name="Backend">The name of the probed sandbox backend.</param>
/// <param name="FailureReason">The optional diagnostic reason when <paramref name="IsAvailable"/> is <c>false</c>.</param>
/// <param name="AppArmorRestrictedUserNs">A value indicating whether AppArmor restricts unprivileged user namespaces on Linux.</param>
public sealed record SandboxPreflightResult(
    bool IsAvailable,
    string Backend,
    string? FailureReason = null,
    bool AppArmorRestrictedUserNs = false);
