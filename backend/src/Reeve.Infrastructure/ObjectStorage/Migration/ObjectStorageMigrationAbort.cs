using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal static class ObjectStorageMigrationAbort
{
    internal const string Error = "Aborted by an operator.";

    internal const string AuditAction = "storage.migration.aborted";

    public static Task<int> MarkAbortedAsync(ReeveDbContext db, Guid migrationId, DateTimeOffset now, CancellationToken ct) =>
        db.ObjectStorageMigrations
            .Where(m => m.Id == migrationId
                     && m.Status != ObjectStorageMigrationStatus.Done
                     && m.Status != ObjectStorageMigrationStatus.Failed)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Failed)
                .SetProperty(m => m.Error, Error)
                .SetProperty(m => m.CompletedUtc, (DateTimeOffset?)now), ct);
}
