using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadSettingsWriteScope(
    ReeveDbContext db,
    WorkloadSettingsWriteLock writeLock,
    IChangeLog changeLog)
{
    public async Task<WorkloadSettingsWrite> BeginAsync(CancellationToken cancellationToken = default)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var handover = ConfigWrite.Adopt(transaction);
            await writeLock.RunAsync(cancellationToken).ConfigureAwait(false);
            return new WorkloadSettingsWrite(transaction, handover, changeLog);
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
    private readonly ConfigHandover handover;
    private readonly IChangeLog changeLog;

    internal WorkloadSettingsWrite(IDbContextTransaction transaction, ConfigHandover handover, IChangeLog changeLog)
    {
        this.transaction = transaction;
        this.handover = handover;
        this.changeLog = changeLog;
    }

    public async Task CommitAsync(bool appendChangeEntry, CancellationToken cancellationToken = default)
    {
        if (appendChangeEntry)
        {
            ConfigWrite.Defer(transaction, [new ChangeEntry("workload_settings")]);
        }

        await handover.AppendAsync(changeLog, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => transaction.DisposeAsync();
}
