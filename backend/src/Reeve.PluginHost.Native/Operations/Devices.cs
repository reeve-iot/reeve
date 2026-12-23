using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Native;

internal sealed class DeviceOperations : OperationGroup
{
    private static readonly IReadOnlyList<(string Name, Func<NativeHost, object?> Find)> Services =
    [
        (NativeServices.DevicesRead, host => host.Find<IDeviceReadAccess>()),
        (NativeServices.DevicesControl, host => host.Find<IDeviceControlAccess>()),
        (NativeServices.DevicesEvents, host => host.Find<IDeviceEventContribution>()),
        (NativeServices.Scenes, host => host.Find<ISceneControlAccess>()),
        (NativeServices.Settings, host => host.Find<ISettingsStoreAccess>()),
        (NativeServices.OAuthTokens, host => host.Find<IOAuthClientTokenAccess>()),
        (NativeServices.Cache, host => host.Find<IPluginDistributedCache>()),
        (NativeServices.Storage, host => host.Find<IObjectStorageAccess>()),
        (NativeServices.PushDevices, host => host.Find<IPushDeviceAccess>()),
        (NativeServices.Peers, host => host.Find<IPeerPluginInvoke>()),
        (NativeServices.HttpEgress, host => host.Find<IHttpEgress>()),
        (NativeServices.TlsTrust, host => host.Find<IHostTlsTrust>()),
        (NativeServices.ConnectionOwnership, host => host.Find<IPluginConnectionOwnership>()),
        (NativeServices.Script, host => host.Run is null ? null : host.Find<IScriptHostServices>()),
    ];

    public override void Register(OperationRegistry operations) =>
        operations.Handle(NativeOperations.HostInfo, (host, _, _) => Task.FromResult(InfoOf(host)));

    private static HostInfo InfoOf(NativeHost host)
    {
        var types = host.Services.GrantedDeviceTypes;
        return new HostInfo(
            ScopeOf(host.Scope),
            host.Services.ReplicaId,
            host.Find<IPluginConnectionOwnership>()?.IsMultiReplica ?? true,
            [.. host.Services.GrantedPermissions],
            types.IsAllTypes,
            [.. types.AllowedTypes],
            [.. Services.Where(service => service.Find(host) is not null).Select(service => service.Name)])
        {
            InstanceId = host.InstanceId,
            Run = host.Run is { } run ? new HostRun(run.ExecutionId, run.UserId) : null,
        };
    }

    private static HostScope ScopeOf(NativeScopes scope) => scope switch
    {
        NativeScopes.Instance => HostScope.Instance,
        NativeScopes.Type => HostScope.Type,
        _ => HostScope.Run,
    };
}
