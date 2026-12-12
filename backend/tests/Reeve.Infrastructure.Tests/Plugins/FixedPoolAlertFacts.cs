using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class FixedPoolAlertFacts : IPoolAlertFacts
{
    public static readonly TimeSpan FirstDialWindow = TimeSpan.FromMinutes(2);

    public List<ConnectingPoolFact> Pools { get; } = [];

    public HashSet<string> HostedHere { get; } = new(StringComparer.Ordinal);

    public DateTimeOffset? ReaderStartedAtUtc { get; set; }

    public bool Unreadable { get; set; }

    public int Reads { get; private set; }

    public Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken)
    {
        Reads++;
        return Unreadable
            ? throw new InvalidOperationException("the pool facts are unreadable")
            : Task.FromResult(new PoolAlertFacts([.. Pools], HostedHere, ReaderStartedAtUtc, FirstDialWindow));
    }
}
