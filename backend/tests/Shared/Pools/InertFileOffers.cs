using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Tests.Shared;

internal sealed class InertFileOffers : IPoolFileOffers
{
    public const string Unprepared = "inert-unprepared-digest";

    public static InertFileOffers Instance { get; } = new();

    public ValueTask<PoolFileOffer> ForAsync(
        PoolReplica replica, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new PoolFileOffer(assemblyPath, Unprepared));

    public ValueTask<PoolFileOffer> ForAsync(
        PoolReplicaId replicaId, string poolId, string pluginTypeId, string assemblyPath, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new PoolFileOffer(assemblyPath, Unprepared));
}
