using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AgentSdk.Abstractions.Security;

/// <summary>
/// Shared SSRF address classifier blocking non-public IPv4/IPv6 ranges, embedded-IPv4 transition
/// prefixes, and local host network-interface addresses without storing dotted private literals.
/// </summary>
public static class SsrfAddressClassifier
{
    private static readonly Lazy<HashSet<IPAddress>> s_localInterfaceAddresses = new(CollectLocalInterfaceAddresses);

    /// <summary>
    /// Determines whether <paramref name="address"/> is a blocked non-public, transition, or host-local IP address.
    /// </summary>
    /// <param name="address">The resolved IP address to evaluate.</param>
    /// <param name="allowLoopback">Whether loopback addresses are explicitly permitted.</param>
    /// <param name="includeLocalInterfaces">Whether active local network-interface unicast addresses should be blocked.</param>
    /// <returns><see langword="true"/> when the address must be rejected.</returns>
    public static bool IsBlockedAddress(
        IPAddress address,
        bool allowLoopback = false,
        bool includeLocalInterfaces = true)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return IsBlockedIPv4(address.MapToIPv4(), allowLoopback, includeLocalInterfaces);
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsBlockedIPv4(address, allowLoopback, includeLocalInterfaces);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return IsBlockedIPv6(address, allowLoopback, includeLocalInterfaces);
        }

        return true;
    }

    /// <summary>
    /// Checks whether <paramref name="address"/> falls into a non-public IPv4 block using bitmask comparisons.
    /// </summary>
    private static bool IsBlockedIPv4(IPAddress address, bool allowLoopback, bool includeLocalInterfaces)
    {
        if (includeLocalInterfaces && IsLocalInterfaceAddress(address, allowLoopback))
        {
            return true;
        }

        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
        {
            return true;
        }

        byte b0 = bytes[0];
        byte b1 = bytes[1];
        byte b2 = bytes[2];

        // Loopback 127/8
        if (b0 == 127)
        {
            return !allowLoopback;
        }

        // Unspecified 0/8, RFC 1918 (10/8, 172.16/12, 192.168/16), RFC 6598 CGNAT (100.64/10),
        // link-local/IMDS (169.254/16), IETF/TEST-NET/benchmarking, multicast/reserved (224+/4)
        return b0 == 0
            || b0 == 10
            || (b0 == 100 && b1 >= 64 && b1 <= 127)
            || (b0 == 169 && b1 == 254)
            || (b0 == 172 && b1 >= 16 && b1 <= 31)
            || (b0 == 192 && b1 == 0 && (b2 == 0 || b2 == 2))
            || (b0 == 192 && b1 == 168)
            || (b0 == 198 && (b1 == 18 || b1 == 19))
            || (b0 == 198 && b1 == 51 && b2 == 100)
            || (b0 == 203 && b1 == 0 && b2 == 113)
            || b0 >= 224;
    }

    private static bool IsBlockedIPv6(IPAddress address, bool allowLoopback, bool includeLocalInterfaces)
    {
        if (IPAddress.IPv6Loopback.Equals(address))
        {
            return !allowLoopback;
        }

        if (IPAddress.IPv6None.Equals(address) || IPAddress.IPv6Any.Equals(address))
        {
            return true;
        }

        if (includeLocalInterfaces && IsLocalInterfaceAddress(address, allowLoopback))
        {
            return true;
        }

        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
        {
            return true;
        }

        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out int written) || written != 16)
        {
            return true;
        }

        return IsBlockedIPv6Prefix(b);
    }

    private static bool IsBlockedIPv6Prefix(ReadOnlySpan<byte> b)
    {
        // ULA fc00::/7
        if ((b[0] & 0xFE) == 0xFC)
        {
            return true;
        }

        // IPv4-compatible ::/96 (deprecated)
        if (IsZeroPrefix(b, 12))
        {
            return true;
        }

        // NAT64 well-known 64:ff9b::/96 and local-use 64:ff9b:1::/48
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
        {
            return true;
        }

        // 6to4 2002::/16 (embeds IPv4 in bytes 2..5)
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return true;
        }

        // Teredo 2001:0000::/32
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
        {
            return true;
        }

        // Documentation 2001:db8::/32
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8)
        {
            return true;
        }

        // Discard 100::/64
        if (b[0] == 0x01 && b[1] == 0x00 && b[2] == 0 && b[3] == 0 && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0)
        {
            return true;
        }

        // Multicast ff00::/8
        return b[0] == 0xFF;
    }

    private static bool IsLocalInterfaceAddress(IPAddress address, bool allowLoopback)
    {
        if (allowLoopback && IPAddress.IsLoopback(address))
        {
            return false;
        }

        IPAddress normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return s_localInterfaceAddresses.Value.Contains(normalized);
    }

    private static bool IsZeroPrefix(ReadOnlySpan<byte> bytes, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<IPAddress> CollectLocalInterfaceAddresses()
    {
        HashSet<IPAddress> result = [];
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                IPInterfaceProperties props = nic.GetIPProperties();
                foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                {
                    IPAddress ip = unicast.Address;
                    if (!IPAddress.IsLoopback(ip))
                    {
                        result.Add(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Sandbox or restricted container environments may deny interface enumeration.
        }

        return result;
    }
}
