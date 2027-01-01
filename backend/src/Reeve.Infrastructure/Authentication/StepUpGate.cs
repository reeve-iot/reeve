using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

internal sealed class StepUpGate : IAsyncDisposable
{
    private readonly IDbContextTransaction? transaction;

    private StepUpGate(IDbContextTransaction? transaction) => this.transaction = transaction;

    public static async Task<StepUpGate> PassAsync(
        ReeveDbContext dbContext, Func<CancellationToken, Task<bool>>? commitGate, CancellationToken cancellationToken)
    {
        return commitGate is null
            ? new StepUpGate(null)
            : await PassInTransactionAsync(dbContext, commitGate, cancellationToken);
    }

    public static async Task<StepUpGate> PassInTransactionAsync(
        ReeveDbContext dbContext, Func<CancellationToken, Task<bool>>? commitGate, CancellationToken cancellationToken)
    {
        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            return commitGate is null || await commitGate(cancellationToken)
                ? new StepUpGate(transaction)
                : throw new StepUpRequiredException();
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public Task CommitAsync(CancellationToken cancellationToken) =>
        transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => transaction?.DisposeAsync() ?? ValueTask.CompletedTask;
}
