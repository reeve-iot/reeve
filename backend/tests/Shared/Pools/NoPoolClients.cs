using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Tests.Shared;

internal sealed class NoPoolClients : IPoolClientRoster
{
    public DateTimeOffset? SinceOf(string poolId) => null;

    public static readonly NoPoolClients Instance = new();

    public static PoolRuntimeReader RuntimeReader() => new(
        () => Instance,
        () => throw new InvalidOperationException("No pool is connected, so no supervisor is asked."),
        null!,
        TimeProvider.System,
        NullLogger<PoolRuntimeReader>.Instance);

    public IReadOnlyList<ConnectedPool> Connected() => [];

    public IReadOnlySet<string> Known() => new HashSet<string>();

    public Task NextConnectionAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
}
