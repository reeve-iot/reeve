using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class StorageSwitchStep(ReeveDbContext db, ObjectStorageMigrationEngine engine) : IMaintenanceStep
{
    public const string Name = "storage-switch";

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var open = await db.ObjectStorageMigrations
            .AsNoTracking()
            .Where(m => m.Status == ObjectStorageMigrationStatus.Pending || m.Status == ObjectStorageMigrationStatus.Copying)
            .OrderBy(m => m.Sequence)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefaultAsync(stop)
            .ConfigureAwait(false);
        if (open is not { } switchId)
        {
            return new StepOutcome.Done();
        }

        await engine.RunAsync(switchId, stop).ConfigureAwait(false);
        var ended = await db.ObjectStorageMigrations
            .AsNoTracking()
            .FirstAsync(m => m.Id == switchId, stop)
            .ConfigureAwait(false);
        return new StepOutcome.Done(ended.Status == ObjectStorageMigrationStatus.Done
            ? $"The switch from '{ended.SourceBackend}' to '{ended.TargetBackend}' is done."
            : $"The switch from '{ended.SourceBackend}' to '{ended.TargetBackend}' failed: {ended.Error}");
    }
}
