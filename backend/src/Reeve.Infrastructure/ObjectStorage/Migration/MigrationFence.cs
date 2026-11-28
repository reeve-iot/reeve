using Microsoft.EntityFrameworkCore;
using Reeve.Cluster;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal interface IMigrationFence
{
    Task<IMigrationTransaction> BeginAsync(OwnedContext owner, DbContext db, CancellationToken ct);
}

internal interface IMigrationTransaction : IAsyncDisposable
{
    Task CommitAsync(CancellationToken ct);
}

internal sealed class LibraryMigrationFence : IMigrationFence
{
    public async Task<IMigrationTransaction> BeginAsync(OwnedContext owner, DbContext db, CancellationToken ct) =>
        new Wrapped(await owner.BeginFencedTransactionAsync(db, cancellationToken: ct).ConfigureAwait(false));

    private sealed class Wrapped(FencedDbContextTransaction inner) : IMigrationTransaction
    {
        public Task CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
