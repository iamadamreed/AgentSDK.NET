using System.Net;
using System.Net.Sockets;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Validates <c>WebFetch</c> URLs against scheme restrictions, loopback names, IP literal SSRF ranges,
/// and DNS-resolved IP addresses via <see cref="SsrfAddressClassifier"/>.
/// </summary>
internal sealed class WebFetchUrlValidator(
    Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver)
{
    public async ValueTask<ToolPermissionDecision> ValidateUrlAsync(string rawUrl, CancellationToken ct = default)
    {
        ToolPermissionDecision syncDecision = ValidateUrlSyntaxAndLiteral(rawUrl, out string host, out bool isIpLiteral);
        if (!syncDecision.Allowed || isIpLiteral)
        {
            return syncDecision;
        }

        return await ValidateResolvedHostAsync(host, ct).ConfigureAwait(false);
    }

    private static ToolPermissionDecision ValidateUrlSyntaxAndLiteral(string rawUrl, out string host, out bool isIpLiteral)
    {
        host = string.Empty;
        isIpLiteral = false;

        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return Deny($"Fail-closed: invalid WebFetch URL '{rawUrl}'.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Deny($"WebFetch scheme '{uri.Scheme}' is not allowed; only http and https are permitted.");
        }

        host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (host.Length == 0)
        {
            return Deny("Fail-closed: WebFetch URL has an empty host.");
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return Deny($"WebFetch to loopback host '{host}' is denied.");
        }

        string candidateHost = host.Length >= 2 && host[0] == '[' && host[^1] == ']'
            ? host[1..^1]
            : host;

        if (IPAddress.TryParse(candidateHost, out IPAddress? ipAddress))
        {
            isIpLiteral = true;
            return SsrfAddressClassifier.IsBlockedAddress(ipAddress, allowLoopback: false, includeLocalInterfaces: true)
                ? Deny($"WebFetch to private, loopback, link-local, or mapped IP '{host}' is denied.")
                : new ToolPermissionDecision(Allowed: true);
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private async ValueTask<ToolPermissionDecision> ValidateResolvedHostAsync(string host, CancellationToken ct)
    {
        bool hasCustomResolver = dnsResolver is not null;
        IPAddress[] addresses;
        try
        {
            addresses = hasCustomResolver
                ? await dnsResolver!(host, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            // Explicitly injected resolvers fail closed; default system DNS tolerates offline/non-resolving domains
            // because transport proxies/gateways enforce fail-closed connect-time validation.
            return hasCustomResolver
                ? Deny($"Fail-closed: DNS resolution failed for WebFetch host '{host}' ({ex.Message}).")
                : new ToolPermissionDecision(Allowed: true);
        }
        catch (ArgumentException ex)
        {
            return Deny($"Fail-closed: invalid WebFetch host '{host}' ({ex.Message}).");
        }

        if (addresses.Length == 0)
        {
            return hasCustomResolver
                ? Deny($"Fail-closed: DNS resolution returned no addresses for WebFetch host '{host}'.")
                : new ToolPermissionDecision(Allowed: true);
        }

        foreach (IPAddress address in addresses)
        {
            if (SsrfAddressClassifier.IsBlockedAddress(address, allowLoopback: false, includeLocalInterfaces: true))
            {
                return Deny($"WebFetch host '{host}' resolved to a blocked non-public, loopback, link-local, or local IP address.");
            }
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private static ToolPermissionDecision Deny(string reason) => new(Allowed: false, Reason: reason);
}
