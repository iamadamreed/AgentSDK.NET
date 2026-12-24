namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Specifies the network isolation strategy applied inside an agent sandbox.
/// </summary>
public enum SandboxNetworkMode
{
    /// <summary>No outbound or inbound network access.</summary>
    None = 0,
    /// <summary>Network access restricted through a host-managed proxy socket allowlist.</summary>
    ProxySocketAllowlist = 1,
    /// <summary>Userspace NAT networking provided via pasta.</summary>
    PastaUserspaceNat = 2,
    /// <summary>Loopback-only networking restricted to allowed local ports.</summary>
    LoopbackOnly = 3,
}
