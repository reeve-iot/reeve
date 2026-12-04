using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class CameraEndpoints : IPoolInstanceEndpoints
{
    public void Register(PoolSession session, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        session.Handle(
            CameraTargets.MediaOrigin,
            json.CameraSourceRequest,
            json.MediaOriginAnswer,
            async (request, _, cancellationToken) =>
            {
                var source = instances.ContractOf<ICameraMediaSource>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        var origin = await source.GetMediaOriginAsync(request.SourceId, token).ConfigureAwait(false);
                        return new MediaOriginAnswer(origin is null ? null : CameraWireMapping.ToWire(origin));
                    },
                    cancellationToken).ConfigureAwait(false);
            });
        session.Handle(
            CameraTargets.PlaneIngest,
            json.CameraSourceRequest,
            json.PlaneIngestAnswer,
            async (request, _, cancellationToken) =>
            {
                var source = instances.ContractOf<ICameraPlaneIngestSource>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        var ingest = await source.GetPlaneIngestAsync(request.SourceId, token).ConfigureAwait(false);
                        return new PlaneIngestAnswer(ingest is null ? null : CameraWireMapping.ToWire(ingest));
                    },
                    cancellationToken).ConfigureAwait(false);
            });
    }
}
