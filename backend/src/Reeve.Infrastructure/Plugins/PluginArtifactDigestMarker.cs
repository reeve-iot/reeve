namespace Reeve.Infrastructure.Plugins;

internal static class PluginArtifactDigestMarker
{
    public const string FileName = ".artifact-sha256";

    public static void Write(string directory, string? digest)
    {
        if (Normalize(digest) is { } normalized)
            File.WriteAllText(Path.Combine(directory, FileName), normalized);
    }

    public static async Task WriteAsync(string directory, string? digest, CancellationToken cancellationToken)
    {
        if (Normalize(digest) is { } normalized)
            await File.WriteAllTextAsync(Path.Combine(directory, FileName), normalized, cancellationToken);
    }

    public static bool Matches(string directory, string? expectedDigest)
    {
        var expected = Normalize(expectedDigest);
        if (expected is null)
            return true;

        try
        {
            var markerPath = Path.Combine(directory, FileName);
            return File.Exists(markerPath) && string.Equals(Normalize(File.ReadAllText(markerPath)), expected, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool MatchesOrAdopt(string directory, string? expectedDigest, string? recordedManifestJson)
    {
        if (Matches(directory, expectedDigest))
            return true;

        if (string.IsNullOrWhiteSpace(recordedManifestJson) || File.Exists(Path.Combine(directory, FileName)))
            return false;

        try
        {
            var onDisk = File.ReadAllText(Path.Combine(directory, InstalledPluginManifest.FileName));
            if (!System.Text.Json.Nodes.JsonNode.DeepEquals(
                    System.Text.Json.Nodes.JsonNode.Parse(onDisk), System.Text.Json.Nodes.JsonNode.Parse(recordedManifestJson)))
                return false;

            Write(directory, expectedDigest);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string? Normalize(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return null;

        return PluginArtifactStore.TryNormalizeDigest(digest, out var normalized) ? normalized : digest.Trim().ToLowerInvariant();
    }
}
