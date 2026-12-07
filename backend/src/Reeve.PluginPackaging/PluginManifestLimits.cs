using System.Text;

namespace Reeve.PluginPackaging;

public static class PluginManifestLimits
{
    public const long MaxManifestBytes = 1L * 1024 * 1024;

    public static void Refuse(string manifestJson)
    {
        var bytes = Encoding.UTF8.GetByteCount(manifestJson);
        if (bytes > MaxManifestBytes)
            throw TooLarge(bytes);
    }

    public static PluginManifestException TooLarge(long bytes) =>
        new(PluginManifestReasons.ManifestTooLarge, $"Manifest exceeds 1 MB ({bytes} bytes).");
}
