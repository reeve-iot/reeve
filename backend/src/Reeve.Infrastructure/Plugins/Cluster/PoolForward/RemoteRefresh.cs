namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record RemoteRefresh(IReadOnlySet<Guid> RunningProcesses, IReadOnlyDictionary<string, Guid> PoolHostProcesses);

internal interface IRemoteRefreshObserver
{
    void OnRefreshed(RemoteRefresh refresh);
}
