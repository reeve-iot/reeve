using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

internal sealed record MergeReferenceMap(Guid AbsorbedId, Guid TargetId) : IDeviceReferenceMap
{
    public Guid? MapDevice(Guid oldDeviceId) => oldDeviceId == AbsorbedId ? TargetId : null;

    public (Guid DeviceId, string Key)? MapDeviceKey(Guid oldDeviceId, string key) => oldDeviceId == AbsorbedId ? (TargetId, key) : null;
}

internal sealed record MergedReferenceOutcome(IReadOnlyList<string> SkippedDrafts, IReadOnlyList<DroppedSceneAction> DroppedSceneActions,
    IReadOnlyList<CollapseHelperRef> StayingHelpers, IReadOnlyList<Guid> RewiredAutomations);

internal static class MergedDeviceReferences
{
    private const string AttachedHelperNameIndex = "IX_helpers_scope_name_attached";

    public static async Task<MergedReferenceOutcome> RepointAsync(ReeveDbContext db, IWorkflowDraftRewriter drafts,
        Guid absorbedId, Guid targetId, IReadOnlyCollection<Guid> lockedWorkflowIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Merged-device references are re-pointed inside the merge transaction.");

        var sharedMeter = await (from meter in db.UtilityMeters.AsNoTracking()
                                 where meter.SourceDeviceId == absorbedId
                                 from own in db.UtilityMeters.AsNoTracking()
                                 where own.SourceDeviceId == targetId && own.SourceProperty == meter.SourceProperty
                                 orderby meter.SourceProperty, meter.Id, own.Id
                                 select new { meter.SourceProperty, AbsorbedId = meter.Id, AbsorbedName = meter.Name, TargetId = own.Id, TargetName = own.Name })
            .FirstOrDefaultAsync(cancellationToken);
        if (sharedMeter is not null)
            throw new LogicalDeviceMergeRejectedException(targetId, absorbedId,
                $"Meter '{sharedMeter.AbsorbedName}' ({sharedMeter.AbsorbedId}) of the merged-away device and meter '{sharedMeter.TargetName}' "
                + $"({sharedMeter.TargetId}) of the target both read '{sharedMeter.SourceProperty}'. Remove one of the two meters before merging.");

        var rewired = await AutomationDeviceRewire.ApplyAsync(db, absorbedId, targetId, now, cancellationToken);
        var skipped = (await drafts.RewriteAsync(new MergeReferenceMap(absorbedId, targetId), [absorbedId], lockedWorkflowIds, cancellationToken)).Skipped;
        var droppedActions = await DeviceReferenceMoves.MoveSceneActionsAsync(db, absorbedId, targetId, key => key, cancellationToken);
        await DeviceReferenceMoves.RewriteDashboardsAsync(db, absorbedId, json => AutomationDeviceRewire.Rewrite(json, absorbedId, targetId), now,
            cancellationToken);
        IReadOnlyList<CollapseHelperRef> stayingHelpers;
        try
        {
            stayingHelpers = await DeviceReferenceMoves.MoveHelpersAsync(db, absorbedId, targetId, now, cancellationToken);
        }
        catch (Exception ex) when (IsAttachedHelperNameClash(ex))
        {
            throw new LogicalDeviceMergeRejectedException(targetId, absorbedId,
                "A helper was attached to the target device under the name of a helper being moved while the merge ran. Merge again.", ex);
        }

        foreach (var meter in await db.UtilityMeters.Where(meter => meter.SourceDeviceId == absorbedId).ToListAsync(cancellationToken))
            meter.ReadFrom(targetId, now);
        return new MergedReferenceOutcome(skipped, droppedActions, stayingHelpers, rewired);
    }

    private static bool IsAttachedHelperNameClash(Exception ex) =>
        (ex as Npgsql.PostgresException ?? ex.InnerException as Npgsql.PostgresException) is { SqlState: "23505", ConstraintName: AttachedHelperNameIndex };
}
