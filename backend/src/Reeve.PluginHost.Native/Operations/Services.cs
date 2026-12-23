using Reeve.PluginAbstractions;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class ServiceOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.ScenesList, async (host, _, token) =>
            new SceneListResponse([.. await Scenes(host).WithSceneServiceAsync((scenes, ct) => scenes.GetScenesAsync(ct), token).ConfigureAwait(false)]));
        operations.Handle(NativeOperations.ScenesActivate, (host, request, token) =>
            Scenes(host).WithSceneServiceAsync((scenes, ct) => scenes.ActivateSceneAsync(request.SceneId, ct), token));
        operations.Handle(NativeOperations.PushList, async (host, request, token) =>
            new PushListResponse(await PushDevices(host).GetPushDevicesAsync(request.UserId, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.PushDelete, (host, request, token) => PushDevices(host).DeletePushDeviceAsync(request.PushDeviceId, token));
        operations.Handle(NativeOperations.OAuthTokens, async (host, request, token) =>
            new OAuthTokensResponse(await host.Service<IOAuthClientTokenAccess>(NativeServices.OAuthTokens).GetAsync(request.InstanceId, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.IssueRaise, (host, report, token) => host.Services.IssueRegistry.RaiseIssueAsync(report, token));
        operations.Handle(NativeOperations.IssueClear, (host, request, token) => host.Services.IssueRegistry.ClearIssueAsync(request.Code, request.Subject, token));
        operations.Handle(NativeOperations.AuditWrite, (host, request, token) =>
            host.Services.AuditSink.WriteAsync(request.Action, request.EntityType, request.EntityId, request.ActorUserId, request.Metadata, token));
    }

    private static ISceneControlAccess Scenes(NativeHost host) => host.Service<ISceneControlAccess>(NativeServices.Scenes);

    private static IPushDeviceAccess PushDevices(NativeHost host) => host.Service<IPushDeviceAccess>(NativeServices.PushDevices);
}
