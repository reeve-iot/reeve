namespace Reeve.Infrastructure.BackendCluster;

public interface IReplicaRequests
{
    Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
        string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct);
}
