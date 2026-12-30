namespace Reeve.PluginHost.Protocol.Plugins;

public static class PluginCallCodes
{
    public const string AssemblyNotLoadable = "assembly_not_loadable";
    public const string TypeNotFound = "type_not_found";
    public const string FactoryFailed = "factory_failed";
    public const string DeclarationMismatch = "declaration_mismatch";
    public const string HostTypeMissing = "preflight_host_type_missing";
    public const string InstanceUnknown = "instance_unknown";
    public const string InstanceRestarted = "instance_restarted";
    public const string InstanceExists = "instance_exists";
    public const string PreviousCopyRunning = "previous_copy_running";
    public const string CapabilityMissing = "capability_missing";
    public const string PluginFailed = "plugin_failed";
    public const string PluginNotSupported = "plugin_not_supported";
    public const string ValueNotCarried = "value_not_carried";
    public const string PluginArgumentInvalid = "plugin_argument_invalid";
    public const string PluginForwardedAgain = "plugin_forwarded_again";
    public const string PoolNotRunning = "pool_not_running";
    public const string FlowUnknown = "flow_unknown";
    public const string SubscriberUnknown = "subscriber_unknown";
    public const string SessionUnknown = "session_unknown";
    public const string FilesUnavailable = "plugin_files_unavailable";
    public const string PythonUnfit = "pool_python_unfit";
}

public static class PluginCallData
{
    public const string ExceptionType = "exceptionType";
}
