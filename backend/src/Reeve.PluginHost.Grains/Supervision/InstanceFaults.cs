namespace Reeve.PluginHost.Grains.Supervision;

public static class InstanceFaults
{
    public const string NotStartable = "instance_not_startable";
    public const string TypeNotFound = "type_not_found";
    public const string SecretsUnreadable = "instance_secret_unreadable";
    public const string SpecUnavailable = "instance_spec_unavailable";
    public const string StartFailed = "instance_start_failed";
    public const string StopFailed = "instance_stop_failed";
    public const string LifecycleTimeout = "instance_lifecycle_timeout";
    public const string LifecycleUnconfirmed = "instance_lifecycle_unconfirmed";
    public const string ProcessEnded = "instance_process_ended";
    public const string Resumed = "instance_resumed";

    public static bool IsRefusal(string code) => code is NotStartable or TypeNotFound;

    public static bool IsUnknownOutcome(string code) => code is LifecycleTimeout or LifecycleUnconfirmed;
}

public static class OperatorCodes
{
    public const string NotEnabled = "instance_not_enabled";
    public const string NotRunning = "instance_not_running";
    public const string Unconfirmed = "operation_unconfirmed";
}
