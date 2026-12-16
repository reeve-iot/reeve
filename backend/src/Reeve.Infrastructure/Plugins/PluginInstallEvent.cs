namespace Reeve.Infrastructure.Plugins;

public sealed record PluginInstallEvent(
    string RepositoryId,
    string PluginTypeId,
    string Version,
    string OriginReplicaId,
    string? TargetReplicaId = null,
    Guid? IntentId = null);
