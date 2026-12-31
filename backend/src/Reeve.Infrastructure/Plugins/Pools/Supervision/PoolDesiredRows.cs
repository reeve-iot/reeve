using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PoolDesiredRows
{
    public static async Task<DesiredInputs> ReadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var instances = await db.PluginInstances.AsNoTracking()
            .Select(instance => new
            {
                instance.Id, instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision, instance.DisplayName, instance.DeletingSinceUtc,
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var assignments = await db.PluginPoolAssignments.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var grants = await db.PluginGrants.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new DesiredInputs(
            PluginInstanceState.Build(
                instances.Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision, row.DisplayName)), null),
            PluginPoolAssignmentState.Build(assignments, null),
            PluginTypeState.Build(installations),
            PluginGrantState.Build(grants, null))
        {
            Deleting = instances.Where(row => row.DeletingSinceUtc is not null).Select(row => row.Id).ToHashSet(),
        };
    }

    public static async Task<IReadOnlyList<string>> PoolIdsAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        await db.PluginPools.AsNoTracking().Select(pool => pool.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
}
