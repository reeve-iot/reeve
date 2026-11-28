namespace Reeve.Infrastructure.Plugins;

internal static class PluginReloadMessages
{
    public const string MultiReplicaNote =
        "Plugin instance reloaded successfully. This reload affects this replica only; "
        + "new installs propagate automatically to other replicas when Redis is configured.";
}
