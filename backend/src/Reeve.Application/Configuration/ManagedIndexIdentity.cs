using System.Security.Cryptography;
using System.Text;

namespace Reeve.Application.Configuration;

public static class ManagedIndexIdentity
{
    private static readonly Guid Namespace = Guid.Parse("6f1d3c52-9a47-4e0b-8c61-5b2e7d94a1c3");

    public static string Normalise(string key) => key.Trim().ToLowerInvariant();

    public static Guid RowId(string key) => NameBased(Namespace, $"resource-index:{Normalise(key)}");

    public static Guid CredentialId(string key) => NameBased(Namespace, $"resource-index-credential:{Normalise(key)}");

    public static Guid NameBased(Guid namespaceId, string name)
    {
        Span<byte> prefix = stackalloc byte[16];
        namespaceId.TryWriteBytes(prefix, bigEndian: true, out _);
        var data = new byte[16 + Encoding.UTF8.GetByteCount(name)];
        prefix.CopyTo(data);
        Encoding.UTF8.GetBytes(name, data.AsSpan(16));
        var hash = SHA1.HashData(data);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    public static Guid NameBasedV8(Guid namespaceId, string name)
    {
        var data = new byte[16 + Encoding.UTF8.GetByteCount(name)];
        namespaceId.TryWriteBytes(data, bigEndian: true, out _);
        Encoding.UTF8.GetBytes(name, data.AsSpan(16));
        var hash = SHA256.HashData(data);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
