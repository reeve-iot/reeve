using System.Security.Cryptography;

namespace Reeve.Infrastructure.Plugins;

public static class PluginSigningKeyFingerprint
{
    private const int Ed25519PublicKeyBytes = 32;

    public static string? Compute(string? publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64))
            return null;

        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(publicKeyBase64.Trim());
        }
        catch (FormatException)
        {
            return null;
        }

        if (keyBytes.Length != Ed25519PublicKeyBytes)
            return null;

        return $"SHA256:{Convert.ToHexString(SHA256.HashData(keyBytes)).ToLowerInvariant()}";
    }
}
