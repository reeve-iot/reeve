using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal interface IPluginUninstallTombstoneReader
{
    Task<DateTimeOffset?> FindConfirmedUninstallAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class EfPluginUninstallTombstoneReader(IServiceScopeFactory scopeFactory)
    : IPluginUninstallTombstoneReader
{
    public async Task<DateTimeOffset?> FindConfirmedUninstallAsync(
        string pluginTypeId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginUninstallTombstones.AsNoTracking()
            .Where(tombstone => tombstone.TypeId == pluginTypeId
                && !db.PluginInstallations.AsNoTracking()
                    .Any(installation => installation.PluginTypeId == tombstone.TypeId))
            .Select(tombstone => (DateTimeOffset?)tombstone.UninstalledUtc)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
