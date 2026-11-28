using System.Net;
using System.Net.Sockets;

namespace Reeve.Infrastructure.Onboarding;

public static class NetworkLocationValidator
{
    public static bool IsPrivateLanAddress(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return false;
        }

        if (!IPAddress.TryParse(ipAddress, out var parsed) ||
            !string.Equals(parsed.ToString(), ipAddress.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }

        return parsed.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPrivateIpv4(parsed.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPrivateIpv6(parsed),
            _ => false,
        };
    }

    public static bool IsReachableFromCommissioningHost(string? ipAddress)
    {
        if (!IsPrivateLanAddress(ipAddress))
        {
            return false;
        }

        var value = ipAddress!.Trim();

        if (value.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        var parsed = IPAddress.Parse(value);
        if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }

        return parsed.AddressFamily switch
        {
            AddressFamily.InterNetwork => !IsLinkLocalIpv4(parsed.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => !parsed.IsIPv6LinkLocal,
            _ => false,
        };
    }

    private static bool IsLinkLocalIpv4(byte[] b) => b[0] == 169 && b[1] == 254;

    private static bool IsPrivateIpv4(byte[] b)
    {
        if (b[0] == 10)
        {
            return true;
        }

        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
        {
            return true;
        }

        if (b[0] == 192 && b[1] == 168)
        {
            return true;
        }

        if (b[0] == 169 && b[1] == 254)
        {
            return true;
        }

        return false;
    }

    private static bool IsPrivateIpv6(IPAddress address)
    {
        if (address.IsIPv6Multicast || IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        var b = address.GetAddressBytes();

        if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80)
        {
            return true;
        }

        if ((b[0] & 0xfe) == 0xfc)
        {
            return true;
        }

        return false;
    }
}
