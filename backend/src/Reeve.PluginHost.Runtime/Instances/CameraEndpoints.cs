using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Cameras;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class CameraEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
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
        handlers.Handle(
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
        handlers.Handle(
            CameraTargets.CanNegotiate,
            json.CameraSourceRequest,
            json.CanNegotiateAnswer,
            async (request, _, cancellationToken) =>
            {
                var source = instances.ContractOf<ICameraWebRtcSource>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token => new CanNegotiateAnswer(await source.CanNegotiateAsync(request.SourceId, token).ConfigureAwait(false)),
                    cancellationToken).ConfigureAwait(false);
            });
        handlers.Handle(
            CameraTargets.Open,
            json.WebRtcOpenRequest,
            json.WebRtcOpenAnswer,
            async (request, _, cancellationToken) =>
            {
                var source = instances.ContractOf<ICameraWebRtcSource>(request.InstanceId);
                var sessions = SessionsOf(instances, request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    token => sessions.OpenAsync(source, request.SourceId, request.SessionId, new PoolRoute.Binding(request.ViewerBinding, request.ViewerHome), token),
                    cancellationToken).ConfigureAwait(false);
            });
        handlers.Handle(
            CameraTargets.Send,
            json.WebRtcSendRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (request, _, cancellationToken) =>
            {
                instances.ContractOf<ICameraWebRtcSource>(request.InstanceId);
                var sessions = SessionsOf(instances, request.InstanceId);
                await instances.InvokePluginAsync(
                    request.InstanceId,
                    token => sessions.SendAsync(request.SessionId, request.Signal, token),
                    cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
        handlers.Handle(
            CameraTargets.Close,
            json.WebRtcSessionRef,
            PoolProtocolJson.Default.PoolEmpty,
            async (request, _, cancellationToken) =>
            {
                instances.ContractOf<ICameraWebRtcSource>(request.InstanceId);
                var sessions = SessionsOf(instances, request.InstanceId);
                await instances.InvokePluginAsync(request.InstanceId, _ => sessions.CloseAsync(request.SessionId), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
    }

    private static PoolCameraSessions SessionsOf(PoolInstanceHost instances, Guid instanceId) =>
        instances.HostServicesOf(instanceId)?.Facades.CameraSessions
        ?? throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");
}
