using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras;

public interface ICameraMediaOriginResolver
{
    Task<CameraMediaOrigin?> ResolveAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken);
}

public sealed class CameraMediaOriginResolver(
    IPluginInstanceManager pluginInstanceManager,
    ILogger<CameraMediaOriginResolver>? logger = null) : ICameraMediaOriginResolver
{
    public async Task<CameraMediaOrigin?> ResolveAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<ICameraMediaSource>(pluginInstanceManager.GetPlugin(pluginInstanceId)) is not { } source)
        {
            return null;
        }

        try
        {
            return await source.GetMediaOriginAsync(deviceSourceId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception,
                "Plugin instance {InstanceId} failed to resolve media for {SourceId}.",
                pluginInstanceId, deviceSourceId);
            return null;
        }
    }
}
