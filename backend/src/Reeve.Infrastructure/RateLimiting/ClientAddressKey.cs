using System.Net;
using System.Net.Sockets;

namespace Reeve.Infrastructure.RateLimiting;

public static class ClientAddressKey
{
    public const int Ipv6PrefixLength = 64;

    public const string Unknown = "unknown";

    public static string From(IPAddress? address)
    {
        if (address is null)
        {
            return Unknown;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return address.ToString();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return Unknown;
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, Ipv6PrefixLength / 8, bytes.Length - Ipv6PrefixLength / 8);
        return $"{new IPAddress(bytes)}/{Ipv6PrefixLength}";
    }
}
