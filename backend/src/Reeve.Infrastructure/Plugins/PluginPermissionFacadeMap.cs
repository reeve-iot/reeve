using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginPermissionFacadeMap
{
    public static readonly IReadOnlyDictionary<string, Type> CodeToSubFacade =
        new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            [PluginPermissions.DevicesRead]    = typeof(IDeviceReadAccess),
            [PluginPermissions.DevicesControl] = typeof(IDeviceControlAccess),
            [PluginPermissions.DevicesEventsWrite] = typeof(IDeviceEventContribution),
            [PluginPermissions.ScenesControl]  = typeof(ISceneControlAccess),
            [PluginPermissions.Settings]       = typeof(ISettingsStoreAccess),
            [PluginPermissions.OAuthClient]    = typeof(IOAuthClientTokenAccess),
            [PluginPermissions.HttpOutbound]   = typeof(IHttpEgress),
            [PluginPermissions.MqttOutbound]   = typeof(IMqttEgress),
            [PluginPermissions.Cache]          = typeof(IPluginDistributedCache),
            [PluginPermissions.Storage]        = typeof(IObjectStorageAccess),
            [PluginPermissions.PluginsInvoke]  = typeof(IPeerPluginInvoke),
            [PluginPermissions.UsersPush]      = typeof(IPushDeviceAccess),
            [PluginPermissions.WorkloadsCommand] = typeof(IWorkloadCommandSender),
        };

    public static readonly IReadOnlySet<string> NonFacadeCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        PluginPermissions.HttpEndpoints,
        PluginPermissions.WorkloadsDeploy,
    };

    public static readonly IReadOnlySet<string> BaselineRootMembers = new HashSet<string>(StringComparer.Ordinal)
    {
        "AuditSink", "DeviceEvents", "Cache", "Logger", "IssueRegistry",
        "DataProtector", "ReplicaId", "GrantedPermissions", "GrantedDeviceTypes",
        "TryGet", "Has",
    };
}
