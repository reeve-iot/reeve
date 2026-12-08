using System.Security.Cryptography;

namespace Reeve.Infrastructure.Plugins;

public static class PluginSigningKeyFingerprint
{
    private const int MlDsa65PublicKeyBytes = 1952;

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

        if (keyBytes.Length != MlDsa65PublicKeyBytes)
            return null;

        return $"SHA256:{Convert.ToHexString(SHA256.HashData(keyBytes)).ToLowerInvariant()}";
    }
}
