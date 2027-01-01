using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Watching;

internal sealed partial class ConfigChangeInterceptor(Func<IConfigChanges> changes, ILogger<ConfigChangeInterceptor> logger)
    : ISaveChangesInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
{
    private readonly ConditionalWeakTable<DbContext, IReadOnlySet<ConfigGroup>> saving = [];
    private readonly ConditionalWeakTable<DbTransaction, HashSet<ConfigGroup>> uncommitted = [];
    private readonly ConditionalWeakTable<DbDataReader, IReadOnlySet<ConfigGroup>> reading = [];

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
        PublishInBackground(Saved(eventData.Context));
        return result;
    }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await PublishAsync(Saved(eventData.Context)).ConfigureAwait(false);
        return result;
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => PublishInBackground(Saved(eventData.Context));

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }

    public void SaveChangesCanceled(DbContextEventData eventData) => PublishInBackground(Saved(eventData.Context));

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
        if (reading.Remove(eventData.DataReader, out var groups))
        {
            eventData.DataReader.Close();
            PublishInBackground(groups);
        }

        return result;
    }

    public async ValueTask<InterceptionResult> DataReaderClosingAsync(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (reading.Remove(eventData.DataReader, out var groups))
        {
            await eventData.DataReader.CloseAsync().ConfigureAwait(false);
            await PublishAsync(groups).ConfigureAwait(false);
        }

        return result;
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        PublishInBackground(Take(transaction));

    public Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
        PublishAsync(Take(transaction));

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) =>
        PublishInBackground(Take(transaction));

    public Task TransactionFailedAsync(
        DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default) =>
        PublishAsync(Take(transaction));

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Take(transaction);

    public Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Take(transaction);
        return Task.CompletedTask;
    }

    private void Collect(DbContext? context)
    {
        if (context is not null)
        {
            saving.AddOrUpdate(context, context.ChangeTracker.Entries().SelectMany(ConfigTables.GroupsOf).ToHashSet());
        }
    }

    private IReadOnlySet<ConfigGroup> Saved(DbContext? context) =>
        context is not null && saving.Remove(context, out var groups)
            ? AfterCommit(context.Database.CurrentTransaction?.GetDbTransaction(), groups)
            : None;

    private void CollectReader(DbCommand command, CommandExecutedEventData eventData, DbDataReader reader)
    {
        var groups = AfterCommit(command.Transaction, WrittenBy(command, eventData));
        if (groups.Count > 0)
        {
            reading.AddOrUpdate(reader, groups);
        }
    }

    internal static IReadOnlySet<ConfigGroup> WrittenBy(DbCommand command, CommandEventData eventData, int? affected = null) =>
        eventData.CommandSource switch
        {
            CommandSource.ExecuteUpdate or CommandSource.ExecuteDelete when affected == 0 => None,
            CommandSource.ExecuteUpdate or CommandSource.ExecuteDelete => BulkWriteTagger.GroupsOf(command.CommandText) ?? None,
            CommandSource.ExecuteSqlRaw or CommandSource.FromSqlQuery when eventData.Context is { } context =>
                ConfigWriteDeclarations.DeclaredOn(context) ?? None,
            _ => None,
        };

    private IReadOnlySet<ConfigGroup> AfterCommit(DbTransaction? transaction, IReadOnlySet<ConfigGroup> groups)
    {
        if (transaction is null || groups.Count == 0)
        {
            return groups;
        }

        uncommitted.GetOrCreateValue(transaction).UnionWith(groups);
        return None;
    }

    private IReadOnlySet<ConfigGroup> Take(DbTransaction transaction) =>
        uncommitted.Remove(transaction, out var groups) ? groups : None;

    private void PublishInBackground(IReadOnlySet<ConfigGroup> groups)
    {
        if (groups.Count > 0)
        {
            _ = UnflowedStart.Run(() => PublishAsync(groups));
        }
    }

    private Task PublishAsync(IReadOnlySet<ConfigGroup> groups)
    {
        if (groups.Count == 0)
        {
            return Task.CompletedTask;
        }

        foreach (var group in groups.Where(NoWriterWaitsFor))
        {
            _ = UnflowedStart.Run(() => AnnounceAsync(group));
        }

        return Task.WhenAll(groups.Where(group => !NoWriterWaitsFor(group)).Select(AnnounceAsync));
    }

    private static bool NoWriterWaitsFor(ConfigGroup group) =>
        group is ConfigGroup.Alerts or ConfigGroup.Deployments or ConfigGroup.Deliveries or ConfigGroup.Upkeep
            or ConfigGroup.References;

    private async Task AnnounceAsync(ConfigGroup group)
    {
        try
        {
            await changes().PublishAsync(group, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogPublishFailed(logger, exception, group);
        }
    }

    private static readonly IReadOnlySet<ConfigGroup> None = new HashSet<ConfigGroup>();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The change of the configuration group {Group} was saved but not announced; a replica applies it with the next change of the group.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, ConfigGroup group);
}
