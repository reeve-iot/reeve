using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginInstanceQueries
{
    internal static Task<PluginInstance?> OldestInstanceAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        return db.PluginInstances.AsNoTracking()
            .Where(i => i.PluginTypeId == pluginTypeId && i.DeletingSinceUtc == null)
            .OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
