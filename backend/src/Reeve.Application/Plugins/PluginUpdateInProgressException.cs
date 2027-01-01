namespace Reeve.Application.Plugins;

public sealed class PluginUpdateInProgressException : Exception
{
    private PluginUpdateInProgressException(string message, Guid? intentId)
        : base(message) => IntentId = intentId;

    public Guid? IntentId { get; }

    public static PluginUpdateInProgressException ForInstance(Guid instanceId, Guid intentId) => new(
        $"Plugin instance '{instanceId}' is being updated (update {intentId}). Let the update complete, or abandon it, before deleting the instance.",
        intentId);

    public static PluginUpdateInProgressException OperationOpenForInstance(Guid instanceId) => new(
        $"The plugin of instance '{instanceId}' is being installed, updated or uninstalled. Delete the instance again once that has ended.",
        null);

    public static PluginUpdateInProgressException ForRepository(Guid repositoryId, Guid intentId) => new(
        $"Plugin repository '{repositoryId}' is the source of an update in progress (update {intentId}). Let the update complete, or abandon it, before deleting the repository.",
        intentId);

    public static PluginUpdateInProgressException OperationOpenForRepository(Guid repositoryId) => new(
        $"Plugin repository '{repositoryId}' is the source of a plugin being installed, updated or uninstalled. Delete it again once that has ended.",
        null);

    public static PluginUpdateInProgressException ForPluginType(string pluginTypeId, Guid intentId) => new(
        $"Plugin type '{pluginTypeId}' has an update cohort in progress (update {intentId}). Let the cohort complete or abandon it before creating another instance.",
        intentId);

    public static PluginUpdateInProgressException UpdatePendingForPluginType(string pluginTypeId) => new(
        $"Plugin type '{pluginTypeId}' is being installed or updated. Change its permissions and consent again once that has ended.",
        null);

    public static PluginUpdateInProgressException OperationOpenForPluginType(string pluginTypeId) => new(
        $"Plugin type '{pluginTypeId}' is being installed, updated or uninstalled. Create the instance again once that has ended.",
        null);
}
