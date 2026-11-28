using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Reeve.Infrastructure.Tests;

internal static class DistinctInMemoryTransactions
{
    public static DbContextOptionsBuilder<TContext> UseDistinctTransactions<TContext>(this DbContextOptionsBuilder<TContext> builder)
        where TContext : DbContext
    {
        builder.ReplaceService<IDbContextTransactionManager, DistinctTransactionManager>();
        return builder;
    }

    private sealed class DistinctTransactionManager : IDbContextTransactionManager
    {
        public IDbContextTransaction? CurrentTransaction => null;

        public IDbContextTransaction BeginTransaction() => new Transaction();

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbContextTransaction>(new Transaction());

        public void CommitTransaction()
        {
        }

        public void RollbackTransaction()
        {
        }

        public Task CommitTransactionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RollbackTransactionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void ResetState()
        {
        }

        public Task ResetStateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Transaction : IDbContextTransaction
    {
        public Guid TransactionId { get; } = Guid.NewGuid();

        public void Commit()
        {
        }

        public void Rollback()
        {
        }

        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
