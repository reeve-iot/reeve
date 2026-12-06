using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledFacades
{
    private static readonly (string Name, Func<IPluginHostServices, bool> IsHeld)[] Carried =
    [
        (HostFacades.DevicesRead, host => host.Has<IDeviceReadAccess>()),
        (HostFacades.DevicesControl, host => host.Has<IDeviceControlAccess>()),
        (HostFacades.DeviceEvents, host => host.Has<IDeviceEventContribution>()),
        (HostFacades.Scenes, host => host.Has<ISceneControlAccess>()),
        (HostFacades.Settings, host => host.Has<ISettingsStoreAccess>()),
        (HostFacades.OAuthTokens, host => host.Has<IOAuthClientTokenAccess>()),
        (HostFacades.Cache, host => host.Has<IPluginDistributedCache>()),
        (HostFacades.PushDevices, host => host.Has<IPushDeviceAccess>()),
        (HostFacades.WorkloadCommands, host => host.Has<IWorkloadCommandSender>()),
        (HostFacades.WorkloadObservation, host => host.Has<IWorkloadObservationView>()),
        (HostFacades.WorkloadEndpoints, host => host.Has<IWorkloadEndpointResolver>()),
        (HostFacades.Peers, host => host.Has<IPeerPluginInvoke>()),
        (HostFacades.HttpEgress, host => host.Has<IHttpEgress>()),
        (HostFacades.TlsTrust, host => host.Has<IHostTlsTrust>()),
        (HostFacades.Storage, host => host.Has<IObjectStorageAccess>()),
        (HostFacades.ConnectionOwnership, host => host.Has<IPluginConnectionOwnership>()),
    ];

    public static IReadOnlyList<string> NamesHeldBy(IPluginHostServices host, PooledBindingKind kind) =>
        Carried
            .Where(facade => facade.IsHeld(host) && (kind == PooledBindingKind.Instance || facade.Name != HostFacades.ConnectionOwnership))
            .Select(facade => facade.Name)
            .ToList();
}
