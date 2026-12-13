namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record RemoteRefresh(IReadOnlySet<Guid> RunningProcesses, IReadOnlyDictionary<string, Guid> PoolHostProcesses, bool FeedSubscribed = false);

internal interface IRemoteRefreshObserver
{
    void OnRefreshed(RemoteRefresh refresh);
}
