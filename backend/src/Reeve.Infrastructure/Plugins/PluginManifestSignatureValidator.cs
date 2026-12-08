using System.Text.RegularExpressions;

namespace Reeve.Infrastructure.Plugins;

internal static partial class PluginManifestSignatureValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}$", RegexOptions.None)]
    private static partial Regex Base64Regex();

    private const int PublicKeyBase64Length = Reeve.Domain.Entities.TrustedSigningKey.PublicKeyBase64Length;

    public static IReadOnlyList<string> ValidateSignatureFields(string? signature, string? signedBy) =>
        Reeve.PluginPackaging.PluginManifestSignatureRules.ValidateSignatureFields(signature, signedBy);

    public static IReadOnlyList<string> ValidatePublicKey(string publicKey)
    {
        var errors = new List<string>();
        var trimmed = publicKey.Trim();

        if (!Base64Regex().IsMatch(trimmed))
        {
            errors.Add("Public key is not valid base64 (no whitespace or newlines allowed).");
            return errors;
        }

        if (trimmed.Length != PublicKeyBase64Length)
        {
            errors.Add($"Public key base64 length must be {PublicKeyBase64Length} characters (1952 bytes of an ML-DSA-65 public key). Got {trimmed.Length}.");
            return errors;
        }

        try
        {
            var decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length != Reeve.Domain.Entities.TrustedSigningKey.PublicKeyBytes)
                errors.Add($"Public key must decode to exactly 1952 bytes (ML-DSA-65). Got {decoded.Length} bytes.");
            else if (!string.Equals(Convert.ToBase64String(decoded), trimmed, StringComparison.Ordinal))
                errors.Add("Public key is not in canonical base64: its last character carries bits that are not part of the key.");
        }
        catch (FormatException)
        {
            errors.Add("Public key is not valid base64 (decoding failed).");
        }

        return errors;
    }

    public static string CanonicalPublicKey(string publicKey)
    {
        try
        {
            var decoded = Convert.FromBase64String(publicKey.Trim());
            return decoded.Length == Reeve.Domain.Entities.TrustedSigningKey.PublicKeyBytes ? Convert.ToBase64String(decoded) : publicKey;
        }
        catch (FormatException)
        {
            return publicKey;
        }
    }
}
