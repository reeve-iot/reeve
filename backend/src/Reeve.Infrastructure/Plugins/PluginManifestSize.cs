using Reeve.Application.Plugins;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginManifestSize
{
    public static void Refuse(string manifestJson)
    {
        try
        {
            PluginManifestLimits.Refuse(manifestJson);
        }
        catch (PluginManifestException ex)
        {
            throw new PluginInstallFailedException(ex.Reason, ex.Message);
        }
    }

    public static PluginInstallFailedException TooLarge(long bytes) =>
        new(PluginManifestReasons.ManifestTooLarge, PluginManifestLimits.TooLarge(bytes).Message);
}
