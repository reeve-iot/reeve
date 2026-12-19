using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Tests.Shared;

internal sealed class ConnectedPoolClients : IPoolClientRoster
{
    private readonly List<string> connected = [];

    public void Connect(string poolId) => connected.Add(poolId);

    public DateTimeOffset? SinceOf(string poolId) => null;

    public IReadOnlyList<ConnectedPool> Connected() =>
        [.. connected.Select(poolId => new ConnectedPool(poolId, NSubstitute.Substitute.For<Orleans.IClusterClient>()))];

    public IReadOnlySet<string> Known() => connected.ToHashSet();

    public Task NextConnectionAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
}
