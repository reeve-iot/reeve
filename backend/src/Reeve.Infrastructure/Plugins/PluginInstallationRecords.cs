using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstallationRecords
{
    Task<IReadOnlyList<PluginInstallation>> ReadAllAsync(CancellationToken cancellationToken);

    Task<PluginInstallation?> FindAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class EfPluginInstallationRecords(IServiceScopeFactory scopes) : IPluginInstallationRecords
{
    public async Task<IReadOnlyList<PluginInstallation>> ReadAllAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstallations
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<PluginInstallation?> FindAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.FindInstallationAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class TransactionPluginInstallationRecords(ReeveDbContext db, IPluginInstallationRecords committed)
    : IPluginInstallationRecords
{
    public Task<IReadOnlyList<PluginInstallation>> ReadAllAsync(CancellationToken cancellationToken)
        => committed.ReadAllAsync(cancellationToken);

    public Task<PluginInstallation?> FindAsync(string pluginTypeId, CancellationToken cancellationToken)
        => db.Database.CurrentTransaction is null
            ? committed.FindAsync(pluginTypeId, cancellationToken)
            : db.FindInstallationAsync(pluginTypeId, cancellationToken);
}
