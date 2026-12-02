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
}
