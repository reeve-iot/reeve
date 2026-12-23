using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginNative;

namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private Task<string>? DeviceAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "host.info" => AnswerAsync(Task.FromResult(Info())),
        _ => null,
    };

    private HostInfo Info()
    {
        (string Name, object? Facade)[] services =
        [
            (NativeServices.DevicesRead, host.TryGet<IDeviceReadAccess>()),
            (NativeServices.Settings, host.TryGet<ISettingsStoreAccess>()),
            (NativeServices.ConnectionOwnership, host.TryGet<IPluginConnectionOwnership>()),
        ];
        return new HostInfo(
            HostScope.Instance,
            host.ReplicaId,
            host.TryGet<IPluginConnectionOwnership>()!.IsMultiReplica,
            [.. host.GrantedPermissions],
            host.GrantedDeviceTypes.IsAllTypes,
            [.. host.GrantedDeviceTypes.AllowedTypes],
            [.. services.Where(service => service.Facade is not null).Select(service => service.Name)])
        {
            InstanceId = instanceId,
        };
    }
}
