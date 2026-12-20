namespace Reeve.Application.ReplicaStatus;

public sealed record ConnectingPoolFact(string PoolId, int RequiredProcesses);

public sealed record PoolAlertFacts(IReadOnlyList<ConnectingPoolFact> ConnectingPools);

public interface IPoolAlertFacts
{
    Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken);
}
