namespace Reeve.Infrastructure.Plugins;

public sealed record PluginInstallEvent(
    string RepositoryId,
    string PluginTypeId,
    string Version,
    string OriginReplicaId);
