using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class DeviceModelReference
{
    public static string Bound(string reference)
    {
        const int maximumLength = 256;
        if (reference.Length <= maximumLength) return reference;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference))).ToLowerInvariant();
        var prefixLength = maximumLength - hash.Length - 1;
        if (char.IsHighSurrogate(reference[prefixLength - 1])) prefixLength--;
        return $"{reference[..prefixLength]}:{hash}";
    }
}
