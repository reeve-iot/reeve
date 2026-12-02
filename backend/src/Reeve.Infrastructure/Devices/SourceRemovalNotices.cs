using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Devices;

namespace Reeve.Infrastructure.Devices;

internal static class SourceRemovalNotices
{
    public const int MaxLength = 500;

    public static string? Describe(IPluginInstanceManager plugins, Guid pluginInstanceId, string externalId, ILogger logger)
    {
        if (PluginCapabilities.Of<IDeviceSourceRemovalHandler>(plugins.GetPlugin(pluginInstanceId)) is not { } handler)
        {
            return null;
        }

        try
        {
            var notice = handler.DescribeSourceRemoval(externalId)?.Trim();
            if (string.IsNullOrEmpty(notice))
            {
                return null;
            }

            return notice.Length <= MaxLength ? notice : notice[..MaxLength];
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} failed to describe the removal of source {SourceId}. Type: {ExceptionType}.",
                pluginInstanceId, externalId, ex.GetType().Name);
            return null;
        }
    }
}
