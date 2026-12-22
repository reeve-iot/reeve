using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PoolDesiredRows
{
    public static async Task<DesiredInputs> ReadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var instances = await db.PluginInstances.AsNoTracking()
            .Select(instance => new { instance.Id, instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var assignments = await db.PluginPoolAssignments.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var uninstalled = await db.PluginUninstallTombstones.AsNoTracking()
            .Where(tombstone => !db.PluginInstallations.Any(installation => installation.PluginTypeId == tombstone.TypeId))
            .Select(tombstone => new { tombstone.TypeId, tombstone.UninstalledUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var grants = await db.PluginGrants.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new DesiredInputs(
            PluginInstanceState.Build(instances.Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision)), null),
            PluginPoolAssignmentState.Build(assignments, null),
            PluginTypeState.Build(installations, [.. uninstalled.Select(row => (row.TypeId, row.UninstalledUtc))], null),
            PluginGrantState.Build(grants, null));
    }
}
