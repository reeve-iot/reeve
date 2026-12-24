namespace Reeve.Application.ReplicaStatus;

public abstract record PoolSilos
{
    private PoolSilos()
    {
    }

    public sealed record Counted(int Active) : PoolSilos;

    public sealed record Unreadable : PoolSilos;
}

public sealed record ConnectingPoolFact(string PoolId, int RequiredProcesses, int Replicas, PoolSilos? Silos)
{
    public IReadOnlyList<string> StartingInstances { get; init; } = [];

    public bool Stopped { get; init; }
}

public sealed record PoolAlertFacts(IReadOnlyList<ConnectingPoolFact> ConnectingPools);

public interface IPoolAlertFacts
{
    Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken);
}
