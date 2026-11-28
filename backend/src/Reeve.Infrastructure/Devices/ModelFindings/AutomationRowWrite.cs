using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class AutomationRowWrite : IAsyncDisposable
{
    private readonly IDbContextTransaction? _own;

    private AutomationRowWrite(IDbContextTransaction? own) => _own = own;

    public static async Task<AutomationRowWrite> BeginAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        CancellationToken cancellationToken, Func<Task>? beforeRowLocks = null)
    {
        var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false) : null;
        var write = new AutomationRowWrite(own);
        try
        {
            if (beforeRowLocks is not null) await beforeRowLocks().ConfigureAwait(false);
            await AutomationModelBlock.LockAsync(db, automationIds, cancellationToken).ConfigureAwait(false);
            await AutomationModelBlock.RefreshAsync(db, automationIds, cancellationToken).ConfigureAwait(false);
            return write;
        }
        catch
        {
            await write.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task CommitAsync(CancellationToken cancellationToken) => _own?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => _own?.DisposeAsync() ?? ValueTask.CompletedTask;
}
