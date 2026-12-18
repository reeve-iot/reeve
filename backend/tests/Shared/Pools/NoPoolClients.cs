using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Tests.Shared;

internal sealed class NoPoolClients : IPoolClientRoster
{
    public static readonly NoPoolClients Instance = new();

    public IReadOnlyList<ConnectedPool> Connected() => [];

    public IReadOnlySet<string> Known() => new HashSet<string>();

    public Task NextConnectionAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
}
