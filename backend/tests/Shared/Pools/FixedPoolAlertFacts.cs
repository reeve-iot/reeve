using Reeve.Application.ReplicaStatus;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolAlertFacts : IPoolAlertFacts
{
    public List<ConnectingPoolFact> Pools { get; } = [];

    public bool Unreadable { get; set; }

    public int Reads { get; private set; }

    public Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken)
    {
        Reads++;
        return Unreadable
            ? throw new InvalidOperationException("the pool facts are unreadable")
            : Task.FromResult(new PoolAlertFacts([.. Pools]));
    }
}
