using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginInstallationQueries
{
    public static Task<PluginInstallation?> FindInstallationAsync(
        this ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken) =>
        db.PluginInstallations.AsNoTracking()
            .SingleOrDefaultAsync(row => row.PluginTypeId == pluginTypeId, cancellationToken);
}
