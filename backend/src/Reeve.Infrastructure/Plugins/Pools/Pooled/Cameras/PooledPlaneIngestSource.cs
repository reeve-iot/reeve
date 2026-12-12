using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed class PooledPlaneIngestSource(IPooledInstance owner) : ICameraPlaneIngestSource
{
    public async ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default)
    {
        var answer = await owner.CallAsync(
            CameraTargets.PlaneIngest,
            new CameraSourceRequest(owner.InstanceId, deviceSourceId),
            PoolPluginJson.Default.CameraSourceRequest,
            PoolPluginJson.Default.PlaneIngestAnswer,
            PooledCameraReads.Bound,
            cancellationToken).ConfigureAwait(false);
        return answer.Ingest is { } ingest ? PooledCameraReads.ToSdk(ingest) : null;
    }
}
