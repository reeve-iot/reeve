using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Workloads.Consent;

public interface IWorkloadWriteTransaction
{
    Task<T> RunAsync<T>(Func<Task<T>> write, Func<T, bool> keeps, CancellationToken cancellationToken);
}

public sealed partial class WorkloadWriteTransaction(
    ReeveDbContext db,
    WorkloadsDbContext workloads,
    ILogger<WorkloadWriteTransaction> logger) : IWorkloadWriteTransaction
{
    public async Task<T> RunAsync<T>(Func<Task<T>> write, Func<T, bool> keeps, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(keeps);

        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var ownConnectionString = workloads.Database.GetConnectionString();
        workloads.Database.SetDbConnection(db.Database.GetDbConnection(), contextOwnsConnection: false);
        var committed = false;
        try
        {
            await workloads.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken)
                .ConfigureAwait(false);
            var result = await write().ConfigureAwait(false);
            if (keeps(result))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                committed = true;
            }

            return result;
        }
        finally
        {
            try
            {
                if (!committed)
                {
                    await UndoAsync(transaction).ConfigureAwait(false);
                }
            }
            finally
            {
                await ReturnToOwnConnectionAsync(ownConnectionString).ConfigureAwait(false);
            }
        }
    }

    private async Task UndoAsync(IDbContextTransaction transaction)
    {
        db.ChangeTracker.Clear();
        workloads.ChangeTracker.Clear();
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogRollbackFailed(logger, exception);
        }
    }

    private async Task ReturnToOwnConnectionAsync(string? connectionString)
    {
        try
        {
            await workloads.Database.UseTransactionAsync(null).ConfigureAwait(false);
            await workloads.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            workloads.Database.SetDbConnection(null, contextOwnsConnection: true);
            workloads.Database.SetConnectionString(connectionString);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "workloads.write_transaction: the rollback was not confirmed; the database discards the transaction with its connection.")]
    private static partial void LogRollbackFailed(ILogger logger, Exception exception);
}
