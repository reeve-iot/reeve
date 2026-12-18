using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

internal static class ConnectedPools
{
    public static IReadOnlyList<ConnectedPool> Of(params string[] poolIds) =>
        [.. poolIds.Select(poolId => new ConnectedPool(poolId, Substitute.For<IClusterClient>()))];
}
