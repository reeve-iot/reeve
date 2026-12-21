using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolAlertFactsReader(IServiceScopeFactory scopes, IPoolMembership membership, TimeProvider time) : IPoolAlertFacts
{
    public async Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.PluginPools.AsNoTracking()
            .Select(pool => new { pool.Id, pool.RequiredProcesses, pool.Replicas })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var facts = new List<ConnectingPoolFact>(rows.Count);
        foreach (var row in rows.OrderBy(row => row.Id, StringComparer.Ordinal))
        {
            facts.Add(new ConnectingPoolFact(row.Id, row.RequiredProcesses, row.Replicas,
                row.RequiredProcesses > 0 ? await ActiveSilosAsync(row.Id, cancellationToken).ConfigureAwait(false) : null));
        }

        return new PoolAlertFacts(facts);
    }

    private async Task<PoolSilos> ActiveSilosAsync(string poolId, CancellationToken cancellationToken)
    {
        try
        {
            var table = await membership.ReadAllAsync(poolId, cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow().UtcDateTime;
            return new PoolSilos.Counted(table.Members.Count(member => PoolSiloLiveness.IsAlive(member.Item1, now)));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new PoolSilos.Unreadable();
        }
    }
}
