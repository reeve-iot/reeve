using System.Text.Json;

namespace Reeve.Application.Versioning;

public static class PluginManifestEra
{
    public const string SignatureRetiredCode = "signature_retired";

    public const string SignatureRetiredMessage =
        "This release was signed before the SDK split with an algorithm Reeve no longer accepts. Update the plugin to a release signed with ML-DSA-65.";

    private const int RetiredSignatureLength = 64;

    public static bool IsRetiredSignature(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
            return false;
        var text = signature.Trim();
        var buffer = new byte[text.Length / 4 * 3 + 3];
        return Convert.TryFromBase64String(text, buffer, out var written) && written == RetiredSignatureLength;
    }

    public static bool IsSignedUnderRetiredAlgorithm(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(manifestJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (HoldsRetiredSignature(root))
                return true;
            return root.TryGetProperty("builds", out var builds)
                && builds.ValueKind == JsonValueKind.Array
                && builds.EnumerateArray().Any(build => build.ValueKind == JsonValueKind.Object && HoldsRetiredSignature(build));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HoldsRetiredSignature(JsonElement holder) =>
        holder.TryGetProperty("signature", out var signature)
        && signature.ValueKind == JsonValueKind.String
        && IsRetiredSignature(signature.GetString());
}
