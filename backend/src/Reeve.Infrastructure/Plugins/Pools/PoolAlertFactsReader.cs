using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolAlertFactsReader(IServiceScopeFactory scopes) : IPoolAlertFacts
{
    public async Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.PluginPools.AsNoTracking()
            .Select(pool => new { pool.Id, pool.RequiredProcesses })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PoolAlertFacts([.. rows
            .OrderBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => new ConnectingPoolFact(row.Id, row.RequiredProcesses))]);
    }
}
