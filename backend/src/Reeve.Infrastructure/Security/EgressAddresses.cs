using System.Net;
using System.Net.Sockets;

namespace Reeve.Infrastructure.Security;

public enum EgressAddressClass
{
    Public,
    Lan,
    Loopback,
    Unspecified,
    LinkLocal,
    CloudMetadata,
    CarrierGradeNat,
    Multicast,
}

public static class EgressAddresses
{
    private static readonly IPAddress[] CloudMetadataAddresses =
    [
        IPAddress.Parse("192.0.0.192"),
        IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("fd00:ec2::254"),
        IPAddress.Parse("fd20:ce::254"),
        IPAddress.Parse("fd00:c1::a9fe:a9fe"),
        IPAddress.Parse("fd00:a9fe:a9fe::1"),
    ];

    public static IPAddress Normalize(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address;

        var bytes = address.GetAddressBytes();
        if (address.IsIPv4MappedToIPv6)
            return new IPAddress(bytes.AsSpan(12, 4));
        if (IsZero(bytes, 0, 12) && !IsZero(bytes, 12, 3))
            return new IPAddress(bytes.AsSpan(12, 4));
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
        {
            if (IsZero(bytes, 4, 8))
                return new IPAddress(bytes.AsSpan(12, 4));
            if (bytes[4] == 0x00 && bytes[5] == 0x01 && IsZero(bytes, 6, 6))
                return new IPAddress(bytes.AsSpan(12, 4));
        }
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
            return new IPAddress(bytes.AsSpan(2, 4));

        return address.ScopeId == 0 ? address : new IPAddress(bytes);
    }

    public static EgressAddressClass Classify(IPAddress address)
    {
        var normalized = Normalize(address);
        if (CloudMetadataAddresses.Contains(normalized))
            return EgressAddressClass.CloudMetadata;
        var bytes = normalized.GetAddressBytes();
        return normalized.AddressFamily switch
        {
            AddressFamily.InterNetwork => ClassifyV4(bytes),
            AddressFamily.InterNetworkV6 => ClassifyV6(bytes),
            _ => EgressAddressClass.Unspecified,
        };
    }

    private static EgressAddressClass ClassifyV4(byte[] b)
    {
        if (b[0] == 0) return EgressAddressClass.Unspecified;
        if (b[0] == 127) return EgressAddressClass.Loopback;
        if (b[0] == 169 && b[1] == 254) return EgressAddressClass.LinkLocal;
        if (b[0] == 100 && (b[1] & 0xC0) == 64) return EgressAddressClass.CarrierGradeNat;
        if ((b[0] & 0xF0) == 224) return EgressAddressClass.Multicast;
        if (b[0] == 255 && b[1] == 255 && b[2] == 255 && b[3] == 255) return EgressAddressClass.Multicast;
        if ((b[0] & 0xF0) == 240) return EgressAddressClass.Lan;
        if (b[0] == 10) return EgressAddressClass.Lan;
        if (b[0] == 172 && (b[1] & 0xF0) == 16) return EgressAddressClass.Lan;
        if (b[0] == 192 && b[1] == 168) return EgressAddressClass.Lan;
        return EgressAddressClass.Public;
    }

    private static EgressAddressClass ClassifyV6(byte[] b)
    {
        if (IsZero(b, 0, 15))
            return b[15] == 1 ? EgressAddressClass.Loopback : EgressAddressClass.Unspecified;
        if (b[0] == 0xFF) return EgressAddressClass.Multicast;
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return EgressAddressClass.LinkLocal;
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) return EgressAddressClass.Lan;
        if ((b[0] & 0xFE) == 0xFC) return EgressAddressClass.Lan;
        return EgressAddressClass.Public;
    }

    private static bool IsZero(byte[] bytes, int start, int count)
    {
        for (var i = start; i < start + count; i++)
        {
            if (bytes[i] != 0) return false;
        }
        return true;
    }
}
