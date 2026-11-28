using System.Net;
using System.Net.Sockets;

namespace Reeve.Infrastructure.Authorization;

public static class CidrMatcher
{
    public sealed record CidrRange(byte[] NetworkBytes, int PrefixLength, AddressFamily Family);

    public static CidrRange Parse(string cidr)
    {
        if (string.IsNullOrWhiteSpace(cidr))
        {
            throw new FormatException("CIDR string is empty.");
        }

        var trimmed = cidr.Trim();
        var slashIndex = trimmed.IndexOf('/');
        string addressPart;
        int prefixLength;

        if (slashIndex < 0)
        {
            addressPart = trimmed;
            prefixLength = -1;
        }
        else
        {
            addressPart = trimmed[..slashIndex];
            var prefixPart = trimmed[(slashIndex + 1)..];
            if (!int.TryParse(prefixPart, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out prefixLength))
            {
                throw new FormatException($"CIDR '{cidr}' has a non-numeric prefix length.");
            }
        }

        if (!IPAddress.TryParse(addressPart, out var address))
        {
            throw new FormatException($"CIDR '{cidr}' has an invalid IP address part.");
        }

        var bytes = address.GetAddressBytes();
        var maxPrefix = bytes.Length * 8;
        if (prefixLength < 0)
        {
            prefixLength = maxPrefix;
        }

        if (prefixLength > maxPrefix)
        {
            throw new FormatException($"CIDR '{cidr}' has a prefix length larger than the address size.");
        }

        ApplyMask(bytes, prefixLength);
        return new CidrRange(bytes, prefixLength, address.AddressFamily);
    }

    public static bool Contains(CidrRange range, IPAddress candidate)
    {
        if (range is null)
        {
            throw new ArgumentNullException(nameof(range));
        }
        if (candidate is null)
        {
            throw new ArgumentNullException(nameof(candidate));
        }

        var effective = candidate;

        if (candidate.IsIPv4MappedToIPv6)
        {
            effective = candidate.MapToIPv4();
        }

        if (effective.AddressFamily != range.Family)
        {
            return false;
        }

        var candidateBytes = effective.GetAddressBytes();
        if (candidateBytes.Length != range.NetworkBytes.Length)
        {
            return false;
        }

        return PrefixEquals(candidateBytes, range.NetworkBytes, range.PrefixLength);
    }

    public static IReadOnlyList<CidrRange> ParseAll(IEnumerable<string> entries)
    {
        return entries.Select(Parse).ToArray();
    }

    public static bool ContainsAny(IEnumerable<CidrRange> ranges, IPAddress candidate)
    {
        foreach (var range in ranges)
        {
            if (Contains(range, candidate))
            {
                return true;
            }
        }
        return false;
    }

    private static void ApplyMask(byte[] bytes, int prefixLength)
    {
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;

        for (var i = fullBytes; i < bytes.Length; i++)
        {
            if (i == fullBytes && remainingBits > 0)
            {
                var keepHigh = (byte)(0xFF << (8 - remainingBits));
                bytes[i] = (byte)(bytes[i] & keepHigh);
            }
            else
            {
                bytes[i] = 0;
            }
        }
    }

    private static bool PrefixEquals(byte[] candidate, byte[] network, int prefixLength)
    {
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;

        for (var i = 0; i < fullBytes; i++)
        {
            if (candidate[i] != network[i])
            {
                return false;
            }
        }

        if (remainingBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            if ((candidate[fullBytes] & mask) != (network[fullBytes] & mask))
            {
                return false;
            }
        }

        return true;
    }
}
