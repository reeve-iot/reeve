using Microsoft.EntityFrameworkCore;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public static class DeviceModelAdvisoryLocks
{
    internal static AdvisoryLockKey RevalidationKey(Guid deviceId) => AdvisoryLockKey.FromHashedText($"device-model-revalidation:{deviceId:D}");

    internal static AdvisoryLockKey WorkflowKey(Guid workflowId) => AdvisoryLockKey.FromHashedText($"device-model-workflow:{workflowId:D}");

    public static async Task AcquireAsync(ReeveDbContext db, IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        foreach (var deviceId in deviceIds.Distinct().Order())
        {
            await db.Database.AdvisoryXactLockAsync(RevalidationKey(deviceId), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task AcquireWorkflowAsync(ReeveDbContext db, IEnumerable<Guid> workflowIds,
        CancellationToken cancellationToken)
    {
        foreach (var workflowId in workflowIds.Distinct().Order())
        {
            await db.Database.AdvisoryXactLockAsync(WorkflowKey(workflowId), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task AcquireClosureOfAsync(ReeveDbContext db, IReadOnlyCollection<Guid> rootWorkflowIds,
        CancellationToken cancellationToken)
    {
        var closures = await WorkflowClosureLookup.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        await AcquireWorkflowAsync(db, rootWorkflowIds.SelectMany(closures.Of), cancellationToken).ConfigureAwait(false);
    }
}
