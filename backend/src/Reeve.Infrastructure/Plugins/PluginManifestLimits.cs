using System.Text;
using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginManifestLimits
{
    public const long MaxManifestBytes = 1L * 1024 * 1024;

    public static void Refuse(string manifestJson)
    {
        var bytes = Encoding.UTF8.GetByteCount(manifestJson);
        if (bytes > MaxManifestBytes)
            throw TooLarge(bytes);
    }

    public static PluginInstallFailedException TooLarge(long bytes) =>
        new("manifest_too_large", $"Manifest exceeds 1 MB ({bytes} bytes).");
}
