namespace Reeve.Application.Plugins;

public sealed class PluginUpdateInProgressException : Exception
{
    private PluginUpdateInProgressException(string message, Guid? intentId)
        : base(message) => IntentId = intentId;

    public Guid? IntentId { get; }

    public static PluginUpdateInProgressException ForInstance(Guid instanceId, Guid intentId) => new(
        $"Plugin instance '{instanceId}' is being updated (update {intentId}). Let the update complete, abandon it, or give it up if it is at its plugin roll, before deleting the instance.",
        intentId);

    public static PluginUpdateInProgressException UpdateStartHeldForInstance(Guid instanceId) => new(
        $"An update of plugin instance '{instanceId}' is being started, or another instance of its plugin type is being deleted. Try again in a moment; if an update has started, let it complete, abandon it, or give it up if it is at its plugin roll, before deleting the instance.",
        null);

    public static PluginUpdateInProgressException ForRepository(Guid repositoryId, Guid intentId) => new(
        $"Plugin repository '{repositoryId}' is the source of an update in progress (update {intentId}). Let the update complete, abandon it, or give it up if it is at its plugin roll, before deleting the repository.",
        intentId);

    public static PluginUpdateInProgressException ForPluginType(string pluginTypeId, Guid intentId) => new(
        $"Plugin type '{pluginTypeId}' has an update cohort in progress (update {intentId}). Let the cohort complete or abandon it before creating another instance.",
        intentId);

    public static PluginUpdateInProgressException UpdateStartHeldForPluginType(string pluginTypeId) => new(
        $"An update of plugin type '{pluginTypeId}' is being started. Try creating the instance again once it finishes.",
        null);
}
