using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed class PooledCameraMediaSource(IPooledInstance owner, bool remote) : ICameraMediaSource
{
    public async ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default)
    {
        var answer = await owner.CallAsync(
            CameraTargets.MediaOrigin,
            new CameraSourceRequest(owner.InstanceId, deviceSourceId),
            PoolPluginJson.Default.CameraSourceRequest,
            PoolPluginJson.Default.MediaOriginAnswer,
            PooledCameraReads.Bound,
            cancellationToken).ConfigureAwait(false);
        if (answer.Origin is not { } origin)
        {
            return null;
        }

        var read = PooledCameraReads.ToSdk(origin);
        return remote && PooledCameraReads.OnlyTheHostReaches(read.BaseUri) ? throw PooledCameraReads.OriginLocal() : read;
    }
}
