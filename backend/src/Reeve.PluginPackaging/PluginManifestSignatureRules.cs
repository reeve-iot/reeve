using System.Text.RegularExpressions;

namespace Reeve.PluginPackaging;

public static partial class PluginManifestSignatureRules
{
    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}$", RegexOptions.None)]
    private static partial Regex Base64Regex();

    private const int Ed25519SignatureBase64Length = 88;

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
}
