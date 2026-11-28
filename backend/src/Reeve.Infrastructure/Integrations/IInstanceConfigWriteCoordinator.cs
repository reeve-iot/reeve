using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations;

public interface IInstanceConfigWriteCoordinator
{
    Task ExecuteAsync(Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken);
}

public sealed class EfInstanceConfigWriteCoordinator(ReeveDbContext db) : IInstanceConfigWriteCoordinator
{
    public async Task ExecuteAsync(Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        var ownedTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var instance = await db.PluginInstances
                .FromSql($"SELECT * FROM integration.plugin_instances WHERE \"Id\" = {instanceId} FOR NO KEY UPDATE")
                .AsNoTracking()
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var sensitiveNames = instance is null
                ? Array.Empty<string>()
                : Reeve.Infrastructure.Plugins.PluginSensitiveFields.Union(null, instance.SensitiveFieldNamesJson).ToArray();
            await write(sensitiveNames, cancellationToken).ConfigureAwait(false);
            if (ownedTransaction is not null)
                await ownedTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                try
                {
                    await ownedTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            throw;
        }
        finally
        {
            if (ownedTransaction is not null)
                await ownedTransaction.DisposeAsync().ConfigureAwait(false);
        }
    }
}
