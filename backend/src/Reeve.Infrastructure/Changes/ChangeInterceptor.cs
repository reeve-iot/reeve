using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

internal sealed partial class ChangeInterceptor(Func<IChangeChannel> channel, ILogger<ChangeInterceptor> logger)
    : ISaveChangesInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
{
    private readonly ConditionalWeakTable<DbContext, ChangeSet> saving = [];
    private readonly ConditionalWeakTable<DbTransaction, ChangeSet> uncommitted = [];
    private readonly ConditionalWeakTable<DbDataReader, ChangeSet> reading = [];

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        PublishInBackground(Saved(eventData.Context, succeeded: true));
        return result;
    }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await PublishAsync(Saved(eventData.Context, succeeded: true)).ConfigureAwait(false);
        return result;
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) =>
        PublishInBackground(Saved(eventData.Context, succeeded: false));

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }

    public void SaveChangesCanceled(DbContextEventData eventData) =>
        PublishInBackground(Saved(eventData.Context, succeeded: false));

    public Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesCanceled(eventData);
        return Task.CompletedTask;
    }

    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        PublishInBackground(AfterCommit(command.Transaction, WrittenBy(command, eventData, result)));
        return result;
    }

    public async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await PublishAsync(AfterCommit(command.Transaction, WrittenBy(command, eventData, result))).ConfigureAwait(false);
        return result;
    }

    public DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        CollectReader(command, eventData, result);
        return result;
    }

    public ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        CollectReader(command, eventData, result);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult DataReaderClosing(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (reading.Remove(eventData.DataReader, out var changes))
        {
            eventData.DataReader.Close();
            PublishInBackground(changes);
        }

        return result;
    }

    public async ValueTask<InterceptionResult> DataReaderClosingAsync(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (reading.Remove(eventData.DataReader, out var changes))
        {
            await eventData.DataReader.CloseAsync().ConfigureAwait(false);
            await PublishAsync(changes).ConfigureAwait(false);
        }

        return result;
    }

    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        uncommitted.Remove(result);
        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(TransactionStarted(connection, eventData, result));

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        PublishInBackground(Take(transaction));

    public Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
        PublishAsync(Take(transaction));

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) =>
        PublishInBackground(Take(transaction)?.WithoutProofOfCommit());

    public Task TransactionFailedAsync(
        DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default) =>
        PublishAsync(Take(transaction)?.WithoutProofOfCommit());

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Take(transaction);

    public Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Take(transaction);
        return Task.CompletedTask;
    }

    internal static ChangeSet? WrittenBy(DbCommand command, CommandEventData eventData, int? affected = null) =>
        eventData.CommandSource switch
        {
            CommandSource.ExecuteUpdate or CommandSource.ExecuteDelete when affected == 0 => null,
            CommandSource.ExecuteUpdate or CommandSource.ExecuteDelete =>
                Combined(BulkWriteTagger.ChangesOf(command.CommandText), Declared(eventData)),
            CommandSource.ExecuteSqlRaw or CommandSource.FromSqlQuery => Combined(null, Declared(eventData)),
            _ => null,
        };

    private static ChangeSet? Combined(ChangeSet? tagged, ChangeSet? declared) =>
        tagged is null && declared is null ? null : (tagged ?? new ChangeSet()).OverriddenBy(declared);

    private static ChangeSet? Declared(CommandEventData eventData) =>
        eventData.Context is { } context ? ChangeDeclarations.DeclaredOn(context) : null;

    private void Collect(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var changes = new ChangeSet();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            ChangeCatalogue.Product.Collect(entry, changes);
        }

        changes.AddOnceCommitted(context.TakeCommittedWork());
        saving.AddOrUpdate(context, changes);
    }

    private ChangeSet? Saved(DbContext? context, bool succeeded) =>
        context is not null && saving.Remove(context, out var changes)
            ? AfterCommit(context.Database.CurrentTransaction?.GetDbTransaction(), succeeded ? changes : changes.WithoutProofOfCommit())
            : null;

    private void CollectReader(DbCommand command, CommandExecutedEventData eventData, DbDataReader reader)
    {
        var changes = AfterCommit(command.Transaction, WrittenBy(command, eventData));
        if (changes is { IsEmpty: false })
        {
            reading.AddOrUpdate(reader, changes);
        }
    }

    private ChangeSet? AfterCommit(DbTransaction? transaction, ChangeSet? changes)
    {
        if (transaction is null || changes is null || changes.IsEmpty)
        {
            return changes;
        }

        uncommitted.GetValue(transaction, static _ => new ChangeSet()).UnionWith(changes);
        return null;
    }

    private ChangeSet? Take(DbTransaction transaction) =>
        uncommitted.Remove(transaction, out var changes) ? changes : null;

    private void PublishInBackground(ChangeSet? changes)
    {
        if (changes is { IsEmpty: false })
        {
            _ = UnflowedStart.Run(() => PublishAsync(changes));
        }
    }

    private async Task PublishAsync(ChangeSet? changes)
    {
        if (changes is null || changes.IsEmpty)
        {
            return;
        }

        if (changes.Groups.Count > 0 || changes.Changes.Count > 0)
        {
            try
            {
                await channel().PublishAsync(changes, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogPublishFailed(
                    logger, exception, string.Join(", ", changes.Groups),
                    string.Join(", ", changes.Changes.Select(change => change.Kind).Distinct()));
            }
        }

        foreach (var work in changes.OnceCommitted)
        {
            _ = UnflowedStart.Run(work);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A change of the configuration groups [{Groups}] and of [{Kinds}] was saved but not announced; a replica applies it with the next change of the same data.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, string groups, string kinds);
}
