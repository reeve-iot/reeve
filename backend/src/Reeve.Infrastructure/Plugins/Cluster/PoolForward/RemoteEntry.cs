using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record RemoteEntry(
    Guid InstanceId,
    string PluginTypeId,
    string PoolId,
    Guid PoolReplicaId,
    ReplicaProcess Host,
    long Incarnation,
    IReadOnlySet<string> Contracts,
    string? DiscoveryProviderType,
    string? OnboardingKind,
    string? OnboardingDisplayName,
    string? PluginVersion,
    bool HttpEndpoints,
    string? LoadedSha = null,
    string? PendingSha = null)
{
    public PoolForwardDestination Destination => new(Host, PoolId, PoolReplicaId, InstanceId, Incarnation);

    public RemoteKey Key => new(Host.ProcessId, PoolReplicaId, InstanceId, Incarnation);
}

internal readonly record struct RemoteKey(Guid HostProcessId, Guid PoolReplicaId, Guid InstanceId, long Incarnation);
