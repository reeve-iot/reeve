namespace Reeve.Infrastructure.Persistence;

public interface IUserReferences
{
    Task<bool> WriteWhileUserExistsAsync(Guid userId, Func<CancellationToken, Task> write, CancellationToken cancellationToken);
}

public sealed class UserReferences(ReeveDbContext db) : IUserReferences
{
    public async Task<bool> WriteWhileUserExistsAsync(
        Guid userId, Func<CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await UserRows.LockForReferenceAsync(db, userId, cancellationToken).ConfigureAwait(false))
            return false;

        await write(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
