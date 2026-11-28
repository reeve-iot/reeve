using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstanceLifecycleWriter
{
    Task<bool> MarkDeletionAsync(Guid instanceId, string holder, CancellationToken ct);

    Task<bool> ClearDeletionMarkAsync(Guid instanceId, string holder, string? priorMark, CancellationToken ct);

    Task<bool> BeginDeletingAsync(Guid instanceId, string holder, DateTimeOffset now, CancellationToken ct);

    Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, string holder, DateTimeOffset now, CancellationToken ct);

    Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);

    Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);
}

public sealed class PluginInstanceLifecycleWriter(ReeveDbContext dbContext, Reeve.Cluster.IChangeLog changeLog) : IPluginInstanceLifecycleWriter
{
    public async Task<bool> MarkDeletionAsync(Guid instanceId, string holder, CancellationToken ct)
    {
        await using var scope = await OpenAsync(ct);
        var written = await dbContext.PluginInstances.Where(row => row.Id == instanceId).AppendedToChangeLog()
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.DeletionHolder, holder), ct) > 0;
        if (written && scope.Owns)
            await changeLog.AppendAsync(scope.Transaction, [ChangeOf(instanceId)], ct);
        await scope.CommitAsync(written, ct);
        return written;
    }

    public async Task<bool> ClearDeletionMarkAsync(Guid instanceId, string holder, string? priorMark, CancellationToken ct)
    {
        await using var scope = await OpenAsync(ct);
        var written = await dbContext.PluginInstances.Where(row => row.Id == instanceId && row.DeletionHolder == holder && row.DeletingSinceUtc == null).AppendedToChangeLog()
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.DeletionHolder, priorMark), ct) > 0;
        if (written && scope.Owns)
            await changeLog.AppendAsync(scope.Transaction, [ChangeOf(instanceId)], ct);
        await scope.CommitAsync(written, ct);
        return written;
    }

    public async Task<bool> BeginDeletingAsync(Guid instanceId, string holder, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = await OpenAsync(ct);
        var written = await dbContext.PluginInstances.Where(row => row.Id == instanceId).AppendedToChangeLog()
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, false)
                .SetProperty(entity => entity.DeletingSinceUtc, entity => entity.DeletingSinceUtc ?? now)
                .SetProperty(entity => entity.DeletionCause, (string?)null)
                .SetProperty(entity => entity.DeletionHolder, holder)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (written && scope.Owns)
            await changeLog.AppendAsync(scope.Transaction, [ChangeOf(instanceId)], ct);
        await scope.CommitAsync(written, ct);
        return written;
    }

    public async Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, string holder, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = await OpenAsync(ct);
        var written = await dbContext.PluginInstances.Where(row => row.Id == instanceId).AppendedToChangeLog()
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.DeletionCause, cause)
                .SetProperty(entity => entity.DeletionHolder, entity => entity.DeletionHolder == holder ? null : entity.DeletionHolder)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (written && scope.Owns)
            await changeLog.AppendAsync(scope.Transaction, [ChangeOf(instanceId)], ct);
        await scope.CommitAsync(written, ct);
        return written;
    }

    public async Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = await OpenAsync(ct);
        var enabled = await dbContext.PluginInstances.Where(row => row.Id == instanceId && row.DeletingSinceUtc == null).AppendedToChangeLog()
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, true)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (enabled && scope.Owns)
            await changeLog.AppendAsync(scope.Transaction, [ChangeOf(instanceId)], ct);
        await scope.CommitAsync(enabled, ct);
        if (enabled)
            return;
        var exists = await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId, ct);
        throw exists ? new PluginInstanceDeletingException(instanceId) : new PluginInstanceNotFoundException(instanceId);
    }

    public async Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = await OpenAsync(ct);
        var disabled = await dbContext.PluginInstances.Where(row => row.Id == instanceId).AppendedToChangeLog()
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, false)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (disabled && scope.Owns)
            await changeLog.AppendAsync(scope.Transaction, [ChangeOf(instanceId)], ct);
        await scope.CommitAsync(disabled, ct);
        if (!disabled)
            throw new PluginInstanceNotFoundException(instanceId);
    }

    private static Reeve.Cluster.ChangeEntry ChangeOf(Guid instanceId) =>
        new(PluginInstanceConvergence.AggregateType, instanceId.ToString());

    private async Task<WriteScope> OpenAsync(CancellationToken ct)
    {
        var owned = dbContext.Database.CurrentTransaction is null ? await dbContext.Database.BeginTransactionAsync(ct) : null;
        return new WriteScope(owned, dbContext.Database.CurrentTransaction!.GetDbTransaction());
    }

    private sealed class WriteScope(IDbContextTransaction? owned, System.Data.Common.DbTransaction transaction) : IAsyncDisposable
    {
        public System.Data.Common.DbTransaction Transaction => transaction;

        public bool Owns => owned is not null;

        public async Task CommitAsync(bool changed, CancellationToken ct)
        {
            if (owned is not null && changed)
                await owned.CommitAsync(ct);
        }

        public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
