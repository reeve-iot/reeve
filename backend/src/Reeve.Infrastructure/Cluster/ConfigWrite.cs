using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cluster;

internal sealed class ConfigWrite : IAsyncDisposable
{
    private static readonly ConditionalWeakTable<IDbContextTransaction, ConfigHandover> Adopted = new();

    private readonly IDbContextTransaction transaction;
    private readonly bool owned;

    private ConfigWrite(IDbContextTransaction transaction, bool owned)
    {
        this.transaction = transaction;
        this.owned = owned;
    }

    public static async Task<ConfigWrite> BeginAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.Database.CurrentTransaction is { } open
            ? new ConfigWrite(open, owned: false)
            : new ConfigWrite(await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false), owned: true);
    }

    public static ConfigHandover Adopt(IDbContextTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        var handover = new ConfigHandover(transaction);
        Adopted.Add(transaction, handover);
        return handover;
    }

    public static void Defer(IDbContextTransaction open, IReadOnlyCollection<ChangeEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return;
        }

        if (!Adopted.TryGetValue(open, out var handover))
        {
            throw new InvalidOperationException(
                "A configuration write joined a transaction whose committer does not append its change-log entries.");
        }

        handover.Add(entries);
    }

    public async Task CompleteAsync(IChangeLog changeLog, IReadOnlyCollection<ChangeEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changeLog);
        ArgumentNullException.ThrowIfNull(entries);

        if (!owned)
        {
            Defer(transaction, entries);
            return;
        }

        if (entries.Count > 0)
        {
            await changeLog.AppendAsync(transaction.GetDbTransaction(), entries, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task AppendBeforeCommitAsync(IDbContextTransaction committing, IChangeLog changeLog,
        IReadOnlyCollection<ChangeEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(committing);
        ArgumentNullException.ThrowIfNull(changeLog);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return;
        }

        await changeLog.AppendAsync(committing.GetDbTransaction(), entries, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => owned ? transaction.DisposeAsync() : ValueTask.CompletedTask;
}

internal sealed class ConfigHandover(IDbContextTransaction transaction)
{
    private readonly HashSet<ChangeEntry> pending = [];

    public void Add(IReadOnlyCollection<ChangeEntry> entries) => pending.UnionWith(entries);

    public Task AppendAsync(IChangeLog changeLog, CancellationToken cancellationToken) =>
        ConfigWrite.AppendBeforeCommitAsync(transaction, changeLog, [.. pending], cancellationToken);
}

public interface IConfigChangeWriter
{
    Task WriteAsync(IReadOnlyCollection<ChangeEntry> entries, Func<Task> write, CancellationToken cancellationToken);
}

public sealed class EfConfigChangeWriter(ReeveDbContext db, IChangeLog changeLog) : IConfigChangeWriter
{
    public async Task WriteAsync(IReadOnlyCollection<ChangeEntry> entries, Func<Task> write, CancellationToken cancellationToken)
    {
        await using var transaction = await ConfigWrite.BeginAsync(db, cancellationToken).ConfigureAwait(false);
        await write().ConfigureAwait(false);
        await transaction.CompleteAsync(changeLog, entries, cancellationToken).ConfigureAwait(false);
    }
}
