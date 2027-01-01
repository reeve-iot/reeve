using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginGrantWrites
{
    public static async Task<IDbContextTransaction?> LockAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql())
        {
            return null;
        }

        var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var key = "plugin-grant:" + pluginTypeId;
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken)
            .ConfigureAwait(false);
        return transaction;
    }

    public static async Task<IDbContextTransaction?> LockUnlessUpdatingAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        var transaction = await LockAsync(db, pluginTypeId, cancellationToken).ConfigureAwait(false);
        try
        {
            await RefuseWhileUpdatingAsync(db, pluginTypeId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        return transaction;
    }

    public static async Task RefuseWhileUpdatingAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (await db.PluginOperations.AsNoTracking()
                .AnyAsync(
                    operation => operation.PluginTypeId == pluginTypeId && operation.FinishedUtc == null
                        && operation.CommittedUtc == null && operation.Kind != PluginOperationKind.Uninstall,
                    cancellationToken)
                .ConfigureAwait(false))
        {
            throw PluginUpdateInProgressException.UpdatePendingForPluginType(pluginTypeId);
        }
    }

    public static Task CommitAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
        => transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;
}
