using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Persistence;
using Reeve.EntityFrameworkCore.AdvisoryLocks;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class WorkloadSettingsWriteLock(ReeveDbContext db)
{
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "The workload settings writer sequence must run inside a transaction it does not begin itself.");
        }

        await db.Database.AdvisoryXactLockAsync(
            AdvisoryLockKey.FromRaw(WorkloadGatewaySettingsAdvisoryLock.Key), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}
