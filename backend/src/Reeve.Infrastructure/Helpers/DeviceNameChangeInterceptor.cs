using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

public sealed class DeviceNameChangeInterceptor : ISaveChangesInterceptor, IDbTransactionInterceptor
{
    private readonly Func<IHelperDeviceRenameHandler> renameHandler;
    private readonly ILogger<DeviceNameChangeInterceptor> logger;

    public DeviceNameChangeInterceptor(
        Func<IHelperDeviceRenameHandler> renameHandler,
        ILogger<DeviceNameChangeInterceptor> logger)
    {
        this.renameHandler = renameHandler;
        this.logger = logger;
    }

    private readonly ConditionalWeakTable<DbContext, PendingChanges> _pending = new();

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        var changes = GetDeviceChanges(eventData.Context);
        ValidateRenamesAsync(eventData.Context, changes, CancellationToken.None).GetAwaiter().GetResult();
        Collect(eventData.Context, changes);
        return result;
    }

    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        var changes = GetDeviceChanges(eventData.Context);
        await ValidateRenamesAsync(eventData.Context, changes, cancellationToken).ConfigureAwait(false);
        Collect(eventData.Context, changes);
        return result;
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        CommitOwnedTransaction(eventData.Context);
        FlushUnlessInTransaction(eventData.Context, committed: true);
        return result;
    }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        await CommitOwnedTransactionAsync(eventData.Context, CancellationToken.None).ConfigureAwait(false);
        FlushUnlessInTransaction(eventData.Context, committed: true);
        return result;
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        RollbackOwnedTransaction(eventData.Context);
        FlushUnlessInTransaction(eventData.Context, committed: false);
    }

    public async Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        await RollbackOwnedTransactionAsync(eventData.Context, CancellationToken.None).ConfigureAwait(false);
        FlushUnlessInTransaction(eventData.Context, committed: false);
    }

    public void SaveChangesCanceled(DbContextEventData eventData) => RollbackAndClear(eventData.Context);

    public async Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        await RollbackOwnedTransactionAsync(eventData.Context, CancellationToken.None).ConfigureAwait(false);
        FlushUnlessInTransaction(eventData.Context, committed: false);
    }

    private async Task ValidateRenamesAsync(
        DbContext? context,
        IReadOnlyList<DeviceChange> changes,
        CancellationToken cancellationToken)
    {
        if (context is not ReeveDbContext db)
            return;

        var renames = changes.Where(change => change.Rename).ToArray();
        var userRenames = renames.Where(change => change.UserInitiated).ToArray();
        if (userRenames.Length == 0)
            return;

        var pending = _pending.GetValue(context, static _ => new PendingChanges());
        if (db.Database.CurrentTransaction is null && HelperDependencyGraph.IsRelational(db))
        {
            pending.OwnedTransaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            SubscribeSaveChangesFailed(context, pending);
        }

        try
        {
            var graph = await HelperDependencyGraph.LockAndReadAsync(db, cancellationToken).ConfigureAwait(false);
            foreach (var change in userRenames)
                graph.CheckDeviceRename(change.Id, change.Name);
        }
        catch
        {
            await RollbackOwnedTransactionAsync(context, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static DeviceChange[] GetDeviceChanges(DbContext? context)
    {
        if (context is not ReeveDbContext db)
            return [];
        return db.ChangeTracker.Entries<LogicalDevice>()
        .Select(entry =>
        {
            var name = entry.Property(device => device.FriendlyName);
            var renamed = entry.State == EntityState.Modified
                && !StringComparer.Ordinal.Equals(name.OriginalValue, name.CurrentValue);
            return new DeviceChange(entry.Entity.Id, name.OriginalValue, name.CurrentValue,
                renamed, renamed && entry.Entity.IsFriendlyNameUserSet, entry.State == EntityState.Deleted);
        })
        .Where(change => change.Rename || change.Deleted)
        .ToArray();
    }

    private void CommitOwnedTransaction(DbContext? context)
    {
        var task = CommitOwnedTransactionAsync(context, CancellationToken.None);
        task.GetAwaiter().GetResult();
    }

    private async Task CommitOwnedTransactionAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending) || pending.OwnedTransaction is not { } tx)
            return;
        if (!ReferenceEquals(context.Database.CurrentTransaction, tx))
        {
            pending.OwnedTransaction = null;
            UnsubscribeSaveChangesFailed(context, pending);
            await tx.DisposeAsync().ConfigureAwait(false);
            Flush(context, committed: false);
            return;
        }
        UnsubscribeSaveChangesFailed(context, pending);
        try
        {
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            pending.OwnedTransaction = null;
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception rollbackError) { logger.LogWarning(rollbackError, "Could not roll back helper rename transaction after commit failure."); }
            try { Flush(context, committed: false); }
            catch (Exception flushError) { logger.LogWarning(flushError, "Could not flush device-name changes after commit failure."); }
            try { await tx.DisposeAsync().ConfigureAwait(false); }
            catch (Exception disposeError) { logger.LogWarning(disposeError, "Could not dispose helper rename transaction after commit failure."); }
            throw;
        }
        pending.OwnedTransaction = null;
        await tx.DisposeAsync().ConfigureAwait(false);
    }

    private void RollbackOwnedTransaction(DbContext? context)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending))
            return;
        if (pending.OwnedTransaction is { } tx)
        {
            pending.OwnedTransaction = null;
            UnsubscribeSaveChangesFailed(context, pending);
            try { tx.Rollback(); }
            catch (Exception rollbackError) { logger.LogWarning(rollbackError, "Could not roll back helper rename transaction after save failure."); }
            try { tx.Dispose(); }
            catch (Exception disposeError) { logger.LogWarning(disposeError, "Could not dispose helper rename transaction after save failure."); }
        }
        else
        {
            UnsubscribeSaveChangesFailed(context, pending);
        }
    }

    private async Task RollbackOwnedTransactionAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending) || pending.OwnedTransaction is not { } tx)
            return;
        pending.OwnedTransaction = null;
        UnsubscribeSaveChangesFailed(context, pending);
        try { await tx.RollbackAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception rollbackError) { logger.LogWarning(rollbackError, "Could not roll back helper rename transaction after save failure."); }
        try { await tx.DisposeAsync().ConfigureAwait(false); }
        catch (Exception disposeError) { logger.LogWarning(disposeError, "Could not dispose helper rename transaction after save failure."); }
    }

    private void SubscribeSaveChangesFailed(DbContext context, PendingChanges pending)
    {
        UnsubscribeSaveChangesFailed(context, pending);
        pending.SaveChangesFailedHandler = (_, _) => RollbackAfterSaveFailure(context);
        context.SaveChangesFailed += pending.SaveChangesFailedHandler;
    }

    private static void UnsubscribeSaveChangesFailed(DbContext context, PendingChanges pending)
    {
        if (pending.SaveChangesFailedHandler is not { } handler)
            return;
        context.SaveChangesFailed -= handler;
        pending.SaveChangesFailedHandler = null;
    }

    private void RollbackAfterSaveFailure(DbContext context)
    {
        RollbackOwnedTransaction(context);
        try { Flush(context, committed: false); }
        catch (Exception flushError) { logger.LogWarning(flushError, "Could not flush device-name changes after save failure."); }
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        Flush(eventData.Context, committed: true);

    public Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Flush(eventData.Context, committed: true);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        Flush(eventData.Context, committed: false);

    public Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Flush(eventData.Context, committed: false);
        return Task.CompletedTask;
    }

    public async ValueTask<InterceptionResult> RollingBackToSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not { } context || !_pending.TryGetValue(context, out var pending)
            || pending.OwnedTransaction?.TransactionId != eventData.TransactionId)
            return result;
        await RollbackOwnedTransactionAsync(context, CancellationToken.None).ConfigureAwait(false);
        return InterceptionResult.Suppress();
    }

    public ValueTask<InterceptionResult> ReleasingSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default) =>
        eventData.Context is { } context && context.Database.CurrentTransaction?.TransactionId != eventData.TransactionId
            ? new ValueTask<InterceptionResult>(InterceptionResult.Suppress())
            : new ValueTask<InterceptionResult>(result);

    private void Collect(DbContext? context, IReadOnlyList<DeviceChange> changes)
    {
        if (context is not ReeveDbContext db)
            return;

        PendingChanges? pending = null;
        foreach (var change in changes)
        {
            pending ??= _pending.GetValue(context, static _ => new PendingChanges());
            if (change.Rename)
            {
                var from = pending.Renames.TryGetValue(change.Id, out var earlier) ? earlier.From : change.From;
                pending.Renames[change.Id] = (from, change.Name, change.UserInitiated);
            }
        }
        if (pending is not null && db.Database.CurrentTransaction is null)
            SubscribeSaveChangesFailed(context, pending);
    }

    private void FlushUnlessInTransaction(DbContext? context, bool committed)
    {
        if (context?.Database.CurrentTransaction is null)
            Flush(context, committed);
    }

    private void Flush(DbContext? context, bool committed)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending))
            return;

        var renames = pending.Renames.Values.ToArray();
        UnsubscribeSaveChangesFailed(context, pending);
        pending.Renames.Clear();
        if (!committed)
            return;

        var handler = renameHandler();
        foreach (var (from, to, _) in renames)
            handler.OnDeviceRenamed(from, to);
    }

    private void RollbackAndClear(DbContext? context)
    {
        RollbackOwnedTransaction(context);
        FlushUnlessInTransaction(context, committed: false);
    }

    private sealed record DeviceChange(Guid Id, string From, string Name, bool Rename, bool UserInitiated, bool Deleted);

    private sealed class PendingChanges
    {
        public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? OwnedTransaction { get; set; }
        public EventHandler<SaveChangesFailedEventArgs>? SaveChangesFailedHandler { get; set; }
        public Dictionary<Guid, (string From, string To, bool UserInitiated)> Renames { get; } = new();
    }
}
