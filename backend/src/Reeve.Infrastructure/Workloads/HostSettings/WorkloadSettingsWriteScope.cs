using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadSettingsWriteScope(
    ReeveDbContext db,
    WorkloadSettingsWriteLock writeLock)
{
    public async Task<WorkloadSettingsWrite> BeginAsync(CancellationToken cancellationToken = default)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await writeLock.RunAsync(cancellationToken).ConfigureAwait(false);
            return new WorkloadSettingsWrite(transaction);
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

public sealed class WorkloadSettingsWrite : IAsyncDisposable
{
    private readonly IDbContextTransaction transaction;

    internal WorkloadSettingsWrite(IDbContextTransaction transaction) => this.transaction = transaction;

    public Task CommitAsync(CancellationToken cancellationToken = default) => transaction.CommitAsync(cancellationToken);

    public ValueTask DisposeAsync() => transaction.DisposeAsync();
}
