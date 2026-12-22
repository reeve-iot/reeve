using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public interface IPoolActivations
{
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<SiloAddress>>> ReadAsync(
        ConnectedPool pool, IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken);
}

internal sealed class ClusterPoolActivations : IPoolActivations
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<SiloAddress>>> ReadAsync(
        ConnectedPool pool, IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken)
    {
        var grains = instanceIds.ToDictionary(id => pool.Client.GetGrain<IPluginInstanceGrain>(id).GetGrainId());
        var statistics = await pool.Client.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics(null, null, cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        return statistics
            .Where(statistic => grains.ContainsKey(statistic.GrainId))
            .GroupBy(statistic => grains[statistic.GrainId])
            .ToDictionary(group => group.Key, group => (IReadOnlyList<SiloAddress>)[.. group.Select(statistic => statistic.SiloAddress)]);
    }
}
