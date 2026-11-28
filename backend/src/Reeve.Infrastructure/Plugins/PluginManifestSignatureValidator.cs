using System.Text.RegularExpressions;

namespace Reeve.Infrastructure.Plugins;

internal static partial class PluginManifestSignatureValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}$", RegexOptions.None)]
    private static partial Regex Base64Regex();

    private const int Ed25519SignatureBase64Length = 88;

    private const int Ed25519PublicKeyBase64Length = 44;

    public static IReadOnlyList<string> ValidateSignatureFields(string? signature, string? signedBy)
    {
        var errors = new List<string>();

        if (signature != null)
        {
            var trimmed = signature.Trim();

            if (!Base64Regex().IsMatch(trimmed))
                errors.Add("'signature' is not valid base64 (no whitespace or newlines allowed).");
            else if (trimmed.Length != Ed25519SignatureBase64Length)
                errors.Add($"'signature' base64 length must be {Ed25519SignatureBase64Length} characters (64 bytes). Got {trimmed.Length}.");
        }

        if (signedBy != null && signedBy.Length > 200)
            errors.Add("'signedBy' must not exceed 200 characters.");

        return errors;
    }

    public static IReadOnlyList<string> ValidatePublicKey(string publicKey)
    {
        var errors = new List<string>();
        var trimmed = publicKey.Trim();

        if (!Base64Regex().IsMatch(trimmed))
        {
            errors.Add("Public key is not valid base64 (no whitespace or newlines allowed).");
            return errors;
        }

        if (trimmed.Length != Ed25519PublicKeyBase64Length)
        {
            errors.Add($"Public key base64 length must be {Ed25519PublicKeyBase64Length} characters (32 bytes). Got {trimmed.Length}.");
            return errors;
        }

        try
        {
            var decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length != 32)
                errors.Add($"Public key must decode to exactly 32 bytes (Ed25519). Got {decoded.Length} bytes.");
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
            return decoded.Length == 32 ? Convert.ToBase64String(decoded) : publicKey;
        }
        catch (FormatException)
        {
            return publicKey;
        }
    }
}
