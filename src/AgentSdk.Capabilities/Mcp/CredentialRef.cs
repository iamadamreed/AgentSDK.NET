namespace AgentSdk.Capabilities.Mcp;

/// <summary>
/// Symbolic reference to a secret injected at runtime by a credential resolver or gateway proxy.
/// </summary>
/// <param name="Key">Logical secret lookup key.</param>
/// <param name="TargetHeaderOrEnv">Target HTTP header name or environment variable name.</param>
public sealed record CredentialRef(string Key, string TargetHeaderOrEnv);
