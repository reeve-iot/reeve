using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

internal sealed class PoolAnnouncements : IConfigChanges, ISaveChangesInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly ConditionalWeakTable<DbContext, IReadOnlySet<ConfigGroup>> saving = [];
    private readonly ConditionalWeakTable<DbTransaction, HashSet<ConfigGroup>> uncommitted = [];
    private readonly Lock gate = new();
    private readonly List<ConfigGroup> arrived = [];
    private readonly Dictionary<ConfigGroup, int> owed = [];
    private TaskCompletionSource arrival = NewSignal();

    public Task PublishAsync(ConfigGroup group, CancellationToken ct)
    {
        lock (gate)
        {
            arrived.Add(group);
            arrival.SetResult();
            arrival = NewSignal();
        }

        return Task.CompletedTask;
    }

    public async Task<int> SettledAsync()
    {
        using var hang = new CancellationTokenSource(HangGuard);
        while (true)
        {
            Task next;
            string[] missing;
            lock (gate)
            {
                missing =
                [
                    .. owed.Select(pair => (Group: pair.Key, Count: pair.Value - arrived.Count(group => group == pair.Key)))
                        .Where(pair => pair.Count > 0)
                        .Select(pair => $"{pair.Group} x{pair.Count}"),
                ];
                if (missing.Length == 0)
                {
                    return arrived.Count;
                }

                next = arrival.Task;
            }

            try
            {
                await next.WaitAsync(hang.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Owed announcements never arrived: {string.Join(", ", missing)}.");
            }
        }
    }

    public IReadOnlyList<ConfigGroup> Between(int from, int to)
    {
        lock (gate)
        {
            return arrived[from..to];
        }
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context!);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context!);
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Saved(eventData.Context!);
        return result;
    }

    public ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Saved(eventData.Context!);
        return ValueTask.FromResult(result);
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => Saved(eventData.Context!);

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Saved(eventData.Context!);
        return Task.CompletedTask;
    }

    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Written(command, eventData);
        return result;
    }

    public ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Written(command, eventData);
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Commit(transaction);

    public Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Commit(transaction);
        return Task.CompletedTask;
    }

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => Commit(transaction);

    public Task TransactionFailedAsync(
        DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Commit(transaction);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        uncommitted.Remove(transaction);

    public Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        uncommitted.Remove(transaction);
        return Task.CompletedTask;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Collect(DbContext context) =>
        saving.AddOrUpdate(context, context.ChangeTracker.Entries().SelectMany(ConfigTables.GroupsOf).ToHashSet());

    private void Saved(DbContext context)
    {
        if (saving.Remove(context, out var groups))
        {
            Owe(context.Database.CurrentTransaction?.GetDbTransaction(), groups);
        }
    }

    private void Written(DbCommand command, CommandExecutedEventData eventData)
    {
        if (eventData.Context is { } context
            && eventData.CommandSource is not (CommandSource.SaveChanges or CommandSource.Migrations or CommandSource.LinqQuery))
        {
            Owe(command.Transaction, ConfigTables.For(context.Model).GroupsWrittenBy(command.CommandText));
        }
    }

    private void Commit(DbTransaction transaction)
    {
        if (uncommitted.Remove(transaction, out var groups))
        {
            Owe(null, groups);
        }
    }

    private void Owe(DbTransaction? transaction, IReadOnlySet<ConfigGroup> groups)
    {
        if (transaction is not null)
        {
            uncommitted.GetOrCreateValue(transaction).UnionWith(groups);
            return;
        }

        lock (gate)
        {
            foreach (var group in groups)
            {
                owed[group] = owed.GetValueOrDefault(group) + 1;
            }
        }
    }
}
