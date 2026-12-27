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
            return Shorten(handler.DescribeSourceRemoval(externalId));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} failed to describe the removal of source {SourceId}. Type: {ExceptionType}.",
                pluginInstanceId, externalId, ex.GetType().Name);
            return null;
        }
    }

    public static async Task<string?> DescribeAsync(IAsyncSourceRemovalDescriber describer, Guid pluginInstanceId, string externalId, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return Shorten(await describer.DescribeAsync(externalId, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} failed to describe the removal of source {SourceId}. Type: {ExceptionType}.",
                pluginInstanceId, externalId, ex.GetType().Name);
            return null;
        }
    }

    internal static string? Shorten(string? text)
    {
        var notice = text?.Trim();
        if (string.IsNullOrEmpty(notice))
        {
            return null;
        }

        return notice.Length <= MaxLength ? notice : notice[..MaxLength];
    }
}
