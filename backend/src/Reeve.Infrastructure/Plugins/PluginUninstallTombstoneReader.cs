using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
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
        return await db.PluginOperations.AsNoTracking()
            .Where(operation => operation.Kind == PluginOperationKind.Uninstall
                && operation.PluginTypeId == pluginTypeId
                && !db.PluginInstallations.Any(installation => installation.PluginTypeId == pluginTypeId))
            .MaxAsync(operation => (DateTimeOffset?)operation.StartedUtc, cancellationToken)
            .ConfigureAwait(false);
    }
}
