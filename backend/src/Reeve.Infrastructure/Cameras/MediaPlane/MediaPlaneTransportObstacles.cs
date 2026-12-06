using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneTransportObstacles(
    IPluginInstanceManager pluginInstanceManager,
    IOptions<CameraMediaPlaneOptions> options,
    MediaPlaneSwitches switches,
    ILogger<MediaPlaneTransportObstacles> logger) : ICameraTransportObstacles
{
    public async Task<CameraTransportObstacle> ForAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        if (!await NeedsThePlaneAsync(pluginInstanceId, deviceSourceId, cancellationToken).ConfigureAwait(false))
        {
            return CameraTransportObstacle.Unknown;
        }

        if (!options.Value.IsConfigured)
        {
            return CameraTransportObstacle.MediaPlaneNotConfigured;
        }

        var effective = await switches.CurrentAsync(cancellationToken).ConfigureAwait(false);

        return effective.WebRtc || effective.Fmp4
            ? CameraTransportObstacle.Unknown
            : CameraTransportObstacle.MediaPlaneTransportDisabled;
    }

    private async Task<bool> NeedsThePlaneAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<ICameraPlaneIngestSource>(pluginInstanceManager.GetPlugin(pluginInstanceId)) is not { } declaring)
        {
            return false;
        }

        try
        {
            return await declaring.GetPlaneIngestAsync(deviceSourceId, cancellationToken)
                .ConfigureAwait(false) is not null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(
                failure,
                "Plugin instance {InstanceId} failed to say whether {SourceId} needs a media plane.",
                pluginInstanceId,
                deviceSourceId);
            return false;
        }
    }
}
