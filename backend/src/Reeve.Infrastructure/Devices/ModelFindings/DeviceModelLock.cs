using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public static class DeviceModelLock
{
    internal static readonly AdvisoryLockKey Key = AdvisoryLockKey.FromHashedText("device-model-findings");

    public static Task TakeAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.Database.AdvisoryXactLockAsync(Key, cancellationToken: cancellationToken);
}
