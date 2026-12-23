namespace AgentSdk.Abstractions.Security;

/// <summary>
/// Resolves external secrets at runtime inside gateway proxies without placing plaintext tokens on disk.
/// </summary>
public interface ICredentialResolver
{
    /// <summary>
    /// Resolves the secret value associated with <paramref name="key"/>, or <c>null</c> if unavailable.
    /// </summary>
    /// <param name="key">Logical credential key.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<string?> ResolveSecretAsync(string key, CancellationToken ct = default);
}
