namespace Reeve.Application.Plugins;

public class PluginTypeNotFoundException(string pluginTypeId)
    : Exception($"Plugin type '{pluginTypeId}' was not found.");

public sealed class PluginTypeNotRunnableHereException(string pluginTypeId) : PluginTypeNotFoundException(pluginTypeId);

public sealed class PluginTypeNotLoadedException : Exception
{
    public PluginTypeNotLoadedException(string pluginTypeId)
        : base($"Plugin type '{pluginTypeId}' is installed but not loaded on this replica yet. Retry shortly; if it persists, restart this replica.")
    {
    }

    private PluginTypeNotLoadedException(string pluginTypeId, bool safeMode)
        : base($"Plugin type '{pluginTypeId}' is not loaded: this replica is in safe mode and runs no plugins. Leave safe mode, or use a replica that is not in it.")
    {
    }

    public static PluginTypeNotLoadedException InSafeMode(string pluginTypeId) => new(pluginTypeId, safeMode: true);
}

public sealed class PluginInstanceNotFoundException(Guid instanceId)
    : Exception($"Plugin instance '{instanceId}' was not found.");

public sealed class PluginNotInputException(Guid instanceId)
    : Exception($"Plugin instance '{instanceId}' is not an input plugin.");

public sealed class PluginNotOutputException(Guid instanceId)
    : Exception($"Plugin instance '{instanceId}' is not an output plugin.");

public sealed class PluginInstanceNotPoolHostException(string message) : InvalidOperationException(message)
{
    public const string ErrorCode = "not_pool_host";
}

public sealed class PluginInstanceForwardRefusedException(string errorCode, string message) : InvalidOperationException(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed class PluginInstanceNotReloadableException(string message) : InvalidOperationException(message);

public sealed class PluginOperationUnconfirmedException(string message) : Exception(message)
{
    public const string ErrorCode = "plugin_operation_unconfirmed";
}

public sealed class PluginPoolUnreachableException(string message) : Exception(message)
{
    public const string ErrorCode = "plugin_pool_unreachable";
}

public sealed class PluginInstanceNotRunningException(Guid instanceId)
    : Exception($"Plugin instance '{instanceId}' is not running.");

public class PluginInstallFailedException(string reason, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public const string InstallInProgressReason = "install_in_progress";

    public const string HostBuildsMixedReason = "host_builds_mixed";

    public const string NoPluginPoolReason = "no_plugin_pool";

    public const string InstallPoolRequiredReason = "install_pool_required";

    public const string InstallPoolDiffersReason = "install_pool_differs";

    public const string InstallPoolUnknownReason = "install_pool_unknown";

    public const string HostMembershipUnconfirmedReason = "host_membership_unconfirmed";

    public const string FleetSizeUnsetReason = "fleet_size_unset";

    public const string InstanceDeletedReason = "instance_deleted";

    public const string InstanceNotNamedReason = "instance_not_named";

    public const string ReplicaNotServingReason = "replica_not_serving";

    public const string PendingVersionChangedReason = "pending_version_changed";

    public string Reason { get; } = reason;
}

public sealed class PluginRequiredPermissionsMissingException(IReadOnlyList<string> missingCodes)
    : PluginInstallFailedException(
        RequiredPermissionsMissingReason,
        $"This plugin cannot run without: {string.Join(", ", missingCodes)}. Grant them to install.")
{
    public const string RequiredPermissionsMissingReason = "required_permissions_missing";

    public IReadOnlyList<string> MissingCodes { get; } = missingCodes;
}

public sealed class PluginRequiredPermissionsWithheldException(IReadOnlyList<string> missingCodes)
    : Exception($"This plugin cannot run without: {string.Join(", ", missingCodes)}.")
{
    public IReadOnlyList<string> MissingCodes { get; } = missingCodes;
}

public sealed class PluginRequiredFieldsMissingException(IReadOnlyCollection<string> missingFields)
    : Exception($"Required config field(s) missing or empty: {string.Join(", ", missingFields)}")
{
    public IReadOnlyCollection<string> MissingFields { get; } = missingFields;
}

public sealed class PluginConfigFieldInvalidException(IReadOnlyCollection<string> invalidFields)
    : Exception($"Config field(s) have an invalid value: {string.Join(", ", invalidFields)}")
{
    public IReadOnlyCollection<string> InvalidFields { get; } = invalidFields;
}

public sealed class PluginInstanceDeletingException(Guid instanceId)
    : Exception($"Plugin instance '{instanceId}' is being deleted; finish the delete first.")
{
    public Guid InstanceId { get; } = instanceId;
}

public sealed class PluginInstanceDeleteUnfinishedException(Guid instanceId, Exception cause)
    : Exception(
        $"The delete of plugin instance '{instanceId}' did not finish: {cause.Message} The instance is disabled and marked Deleting; retry the delete.",
        cause)
{
    public Guid InstanceId { get; } = instanceId;
}

public sealed class PluginInstanceFeedsUtilityMetersException(
    Guid instanceId, string instanceName, IReadOnlyList<string> meterNames, bool keptDisabled = false)
    : Exception(Utility.MeterSourceRefusal.Explain($"Plugin instance '{instanceName}'", "its devices", meterNames)
        + (keptDisabled ? KeptDisabledNote : ""))
{
    public const string Reason = "utility_meters_use_devices";

    public const string KeptDisabledNote =
        " Its workloads were already torn down, so the instance stays disabled and marked Deleting; remove the meters and retry the delete.";

    public bool KeptDisabled { get; } = keptDisabled;

    public Guid InstanceId { get; } = instanceId;

    public IReadOnlyList<string> MeterNames { get; } = meterNames;
}
