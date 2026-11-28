using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed class RemovedDeviceSignal
{
    private readonly Channel<IReadOnlyList<RemovedDevice>> channel =
        Channel.CreateUnbounded<IReadOnlyList<RemovedDevice>>(new UnboundedChannelOptions { SingleReader = true });

    private long epoch;

    public ChannelReader<IReadOnlyList<RemovedDevice>> Reader => channel.Reader;

    public long Epoch => Interlocked.Read(ref epoch);

    public void Publish(IReadOnlyList<RemovedDevice> devices)
    {
        if (devices.Count == 0) return;
        Interlocked.Increment(ref epoch);
        channel.Writer.TryWrite(devices);
    }
}

public sealed class RemovedDeviceCapture(RemovedDeviceSignal signal) : ISaveChangesInterceptor, IDbTransactionInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<RemovedDevice>> pending = new();

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        EndUnlessInTransaction(eventData.Context, committed: true);
        return result;
    }

    public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        EndUnlessInTransaction(eventData.Context, committed: true);
        return ValueTask.FromResult(result);
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => EndUnlessInTransaction(eventData.Context, committed: false);

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        EndUnlessInTransaction(eventData.Context, committed: false);
        return Task.CompletedTask;
    }

    public void SaveChangesCanceled(DbContextEventData eventData) => EndUnlessInTransaction(eventData.Context, committed: false);

    public Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        EndUnlessInTransaction(eventData.Context, committed: false);
        return Task.CompletedTask;
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => End(eventData.Context, committed: true);

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        End(eventData.Context, committed: true);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => End(eventData.Context, committed: false);

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        End(eventData.Context, committed: false);
        return Task.CompletedTask;
    }

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => End(eventData.Context, committed: false);

    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        End(eventData.Context, committed: false);
        return Task.CompletedTask;
    }

    private void Collect(DbContext? context)
    {
        if (context is not ReeveDbContext db) return;
        var removed = db.ChangeTracker.Entries<LogicalDevice>().Where(entry => entry.State == EntityState.Deleted)
            .Select(entry => new RemovedDevice(entry.Entity.Id, entry.Property(device => device.FriendlyName).OriginalValue)).ToList();
        if (removed.Count > 0) pending.GetValue(context, static _ => []).AddRange(removed);
    }

    private void EndUnlessInTransaction(DbContext? context, bool committed)
    {
        if (context?.Database.CurrentTransaction is null) End(context, committed);
    }

    private void End(DbContext? context, bool committed)
    {
        if (context is null || !pending.TryGetValue(context, out var devices) || devices.Count == 0) return;
        var ended = devices.DistinctBy(device => device.Id).ToArray();
        devices.Clear();
        if (committed) signal.Publish(ended);
    }
}
