namespace Reeve.PluginHost.Protocol.Plugins;

public static class PluginTargets
{
    public const string Describe = "plugin.describe";
    public const string Create = "plugin.create";
    public const string Start = "plugin.start";
    public const string Stop = "plugin.stop";
    public const string Dispose = "plugin.dispose";
    public const string Health = "plugin.health";
    public const string Resync = "plugin.input.resync";
    public const string Command = "plugin.input.command";
    public const string TypedCommand = "plugin.input.typed-command";
    public const string Redescribe = "plugin.input.redescribe";
    public const string Notify = "plugin.sink.notify";
    public const string TestNotify = "plugin.sink.test";
    public const string PeerCall = "plugin.peer.call";
}

public static class HostTargets
{
    public const string Log = "host.log";
    public const string Audit = "host.audit";
    public const string DeviceEvent = "host.device-event";
    public const string RaiseIssue = "host.issue.raise";
    public const string ClearIssue = "host.issue.clear";
    public const string Protect = "host.protect";
    public const string Unprotect = "host.unprotect";
    public const string DevicesVisible = "host.devices.visible";
    public const string DevicesDetails = "host.devices.details";
    public const string DevicesGet = "host.devices.get";
    public const string DevicesMetadataGet = "host.devices.metadata.get";
    public const string DevicesMetadataSet = "host.devices.metadata.set";
    public const string DevicesMetadataDelete = "host.devices.metadata.delete";
    public const string DevicesMetadataAll = "host.devices.metadata.all";
    public const string DevicesCommand = "host.devices.command";
    public const string DevicesRawProperties = "host.devices.raw-properties";
    public const string DevicesContributeEvent = "host.devices.contribute-event";
    public const string ScenesList = "host.scenes.list";
    public const string ScenesActivate = "host.scenes.activate";
    public const string SettingsConfigGet = "host.settings.config.get";
    public const string SettingsConfigSave = "host.settings.config.save";
    public const string SettingsConfigDelete = "host.settings.config.delete";
    public const string SettingsValueGet = "host.settings.value.get";
    public const string SettingsValueSave = "host.settings.value.save";
    public const string OAuthTokensGet = "host.oauth.tokens.get";
    public const string OAuthRefreshContextSet = "host.oauth.refresh-context.set";
    public const string OAuthRefreshContextClear = "host.oauth.refresh-context.clear";
    public const string CacheGet = "host.cache.get";
    public const string CacheGetDelete = "host.cache.get-delete";
    public const string CacheSet = "host.cache.set";
    public const string CacheTrySet = "host.cache.try-set";
    public const string CacheRemove = "host.cache.remove";
    public const string PushList = "host.push.list";
    public const string PushDelete = "host.push.delete";
    public const string WorkloadsSend = "host.workloads.send";
    public const string WorkloadsSendAwait = "host.workloads.send-await";
    public const string WorkloadsOwnership = "host.workloads.ownership";
    public const string WorkloadsEndpoint = "host.workloads.endpoint";
    public const string ObservationFreshness = "host.observation.freshness";
    public const string ObservationCatchUp = "host.observation.catch-up";
    public const string ObservationCheckpoint = "host.observation.checkpoint";
    public const string PeersList = "host.peers.list";
    public const string PeersInvoke = "host.peers.invoke";
}

public static class PluginCallCodes
{
    public const string AssemblyNotLoadable = "assembly_not_loadable";
    public const string TypeNotFound = "type_not_found";
    public const string FactoryFailed = "factory_failed";
    public const string InstanceUnknown = "instance_unknown";
    public const string InstanceExists = "instance_exists";
    public const string PreviousCopyRunning = "previous_copy_running";
    public const string CapabilityMissing = "capability_missing";
    public const string PluginFailed = "plugin_failed";
    public const string PluginNotSupported = "plugin_not_supported";
    public const string ValueNotCarried = "value_not_carried";
    public const string PluginArgumentInvalid = "plugin_argument_invalid";
    public const string PluginForwardedAgain = "plugin_forwarded_again";
    public const string PoolNotRunning = "pool_not_running";
}
