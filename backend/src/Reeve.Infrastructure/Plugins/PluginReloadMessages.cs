namespace Reeve.Infrastructure.Plugins;

internal static class PluginReloadMessages
{
    public const string MultiReplicaNote =
        "Plugin instance reloaded successfully. This reload affects only the replica that ran it, the one named by the replica id of this response; "
        + "new installs propagate automatically to other replicas when Redis is configured.";
}
