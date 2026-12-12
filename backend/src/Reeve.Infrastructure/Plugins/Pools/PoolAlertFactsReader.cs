using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolAlertFactsReader(
    IServiceScopeFactory scopes,
    Func<PluginRegistry> registry,
    IPoolAssignments assignments,
    PoolLaunches launches,
    Func<LocalHostedPools> local,
    HostStartMoment hostStart) : IPoolAlertFacts
{
    public async Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.PluginPools.AsNoTracking()
            .Select(pool => new { pool.Id, pool.CreatedAtUtc, pool.RequiredProcesses })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var enabledTypes = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.IsEnabled)
            .Select(instance => instance.PluginTypeId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var waiting = new Dictionary<string, int>(StringComparer.Ordinal);
        var plugins = registry();
        foreach (var typeId in enabledTypes)
        {
            if (plugins.Find(typeId) is PooledPluginFactory)
            {
                var poolId = assignments.PoolOf(typeId);
                waiting[poolId] = waiting.GetValueOrDefault(poolId) + 1;
            }
        }

        var pools = new List<ConnectingPoolFact>();
        if (launches.Connects(PoolIds.Default))
        {
            pools.Add(new ConnectingPoolFact(PoolIds.Default, null, launches.DefaultRequiredProcesses, waiting.GetValueOrDefault(PoolIds.Default)));
        }

        pools.AddRange(rows
            .OrderBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => new ConnectingPoolFact(row.Id, row.CreatedAtUtc, row.RequiredProcesses, waiting.GetValueOrDefault(row.Id))));
        var hostedHere = local().Current().Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal);
        return new PoolAlertFacts(pools, hostedHere, hostStart.At, PooledPlugin.FirstDialWindow);
    }
}
