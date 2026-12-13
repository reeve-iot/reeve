using System.Collections.Frozen;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record RemoteRefresh(IReadOnlySet<Guid> RunningProcesses, IReadOnlyDictionary<string, Guid> PoolHostProcesses, bool FeedSubscribed = false)
{
    public IReadOnlySet<Guid> Started { get; init; } = FrozenSet<Guid>.Empty;
}

internal interface IRemoteRefreshObserver
{
    void OnRefreshed(RemoteRefresh refresh);
}
