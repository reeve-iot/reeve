using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed record ChannelRewriteRecord(string ObjectType, Guid ObjectId, string OldReference, string NewReference);

internal sealed class ChannelRenumberRewrite(ReeveDbContext db, IWorkflowDraftRewriter drafts, ILogger logger)
{
    private const string AutomationObjectType = "automation";
    public const string AuditEventType = "device.channel.rewritten";

    public async Task<IReadOnlyList<ChannelRewriteRecord>> ApplyAsync(Guid deviceId, Guid eventId,
        IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered, IReadOnlyList<CapabilityAvailabilityDescriptor?> perSource,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!renumbered.Values.Any(number => number is not null)) return [];
        await DeviceModelAdvisoryLocks.AcquireAsync(db, [deviceId], cancellationToken).ConfigureAwait(false);
        var candidates = ChannelRenumberRewritePlanner.Plan(deviceId, renumbered, perSource,
            await ReadReferencesAsync(deviceId, cancellationToken).ConfigureAwait(false));
        var draftCandidates = await drafts.CandidatesAsync([deviceId], cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0 && draftCandidates.Count == 0) return [];

        var automationIds = candidates.Where(item => item.Reference.ObjectType == AutomationObjectType).Select(item => item.Reference.ObjectId)
            .Distinct().Order().ToList();
        await using var automationWrite = await AutomationRowWrite.BeginAsync(db, automationIds, cancellationToken, async () =>
        {
            await DeviceModelAdvisoryLocks.AcquireWorkflowAsync(db, draftCandidates, cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {deviceId} FOR NO KEY UPDATE",
                cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var plan = ChannelRenumberRewritePlanner.Plan(deviceId, renumbered, perSource,
                await ReadReferencesAsync(deviceId, cancellationToken).ConfigureAwait(false))
            .Where(item => item.Reference.ObjectType != AutomationObjectType || automationIds.Contains(item.Reference.ObjectId)).ToList();
        var records = new List<ChannelRewriteRecord>();
        await RewriteTriggersAsync(deviceId, plan, automationIds, records, cancellationToken).ConfigureAwait(false);
        await RewriteSceneActionsAsync(deviceId, plan, records, cancellationToken).ConfigureAwait(false);
        await RewriteLabelsAsync(deviceId, plan, records, cancellationToken).ConfigureAwait(false);
        await RewriteDraftsAsync(deviceId, renumbered, perSource, draftCandidates, records, cancellationToken).ConfigureAwait(false);
        foreach (var record in records) db.AuditEntries.Add(Audit(deviceId, eventId, record, now));
        return records;
    }

    private async Task<IReadOnlyList<DeviceReference>> ReadReferencesAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var references = new List<DeviceReference>();
        references.AddRange(await new AutomationTriggerReferenceSource(db).ReadForDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false));
        references.AddRange(await new SceneActionReferenceSource(db).ReadForDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false));
        references.AddRange(await new ChannelLabelReferenceSource(db).ReadForDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false));
        return references;
    }

    private async Task RewriteTriggersAsync(Guid deviceId, IReadOnlyList<ChannelReferenceRewrite> plan, IReadOnlyList<Guid> automationIds,
        List<ChannelRewriteRecord> records, CancellationToken cancellationToken)
    {
        if (automationIds.Count == 0) return;
        var triggers = await db.AutomationTriggers.AsNoTracking().Where(trigger => automationIds.Contains(trigger.AutomationId))
            .OrderBy(trigger => trigger.AutomationId).ThenBy(trigger => trigger.Id)
            .Select(trigger => new { trigger.Id, trigger.AutomationId, trigger.TriggerTypeId, trigger.ConfigurationJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var trigger in triggers)
        {
            var rewrite = ChannelRenumberTriggerRewrite.Rewrite(trigger.ConfigurationJson,
                trigger.TriggerTypeId.Equals("DeviceEvent", StringComparison.OrdinalIgnoreCase), deviceId, plan);
            if (rewrite is null) continue;
            var json = rewrite.ConfigurationJson;
            var written = await db.AutomationTriggers.Where(item => item.Id == trigger.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ConfigurationJson, json), cancellationToken).ConfigureAwait(false);
            if (written == 0) continue;
            if (rewrite.NewKey is not null)
                records.Add(new(AutomationObjectType, trigger.AutomationId, $"trigger:{trigger.Id}:{rewrite.OldKey}", $"trigger:{trigger.Id}:{rewrite.NewKey}"));
            if (rewrite.NewButton is { } newButton)
                records.Add(new(AutomationObjectType, trigger.AutomationId, $"trigger:{trigger.Id}:buttonIndex:{rewrite.OldButton}",
                    $"trigger:{trigger.Id}:buttonIndex:{newButton}"));
        }
    }

    private async Task RewriteSceneActionsAsync(Guid deviceId, IReadOnlyList<ChannelReferenceRewrite> plan,
        List<ChannelRewriteRecord> records, CancellationToken cancellationToken)
    {
        foreach (var group in plan.Where(item => item.Reference.ObjectType == "scene" && item.Reference.Kind == DeviceReferenceKind.Write
                         && item.Reference.CapabilityKey is not null && item.NewCapabilityKey is not null)
                     .GroupBy(item => (item.Reference.ObjectId, Key: item.Reference.CapabilityKey!, New: item.NewCapabilityKey!)))
        {
            var (sceneId, oldKey, newKey) = (group.Key.ObjectId, group.Key.Key, group.Key.New);
            var actions = await db.SceneDeviceActions.AsNoTracking()
                .Where(action => action.SceneId == sceneId && action.LogicalDeviceId == deviceId && action.CapabilityKey == oldKey)
                .Select(action => action.Id).OrderBy(id => id).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var actionId in actions)
            {
                var written = await db.SceneDeviceActions.Where(action => action.Id == actionId)
                    .ExecuteUpdateAsync(update => update.SetProperty(action => action.CapabilityKey, newKey), cancellationToken).ConfigureAwait(false);
                if (written > 0) records.Add(new("scene", sceneId, $"action:{actionId}:{oldKey}", $"action:{actionId}:{newKey}"));
            }
        }
    }

    private async Task RewriteLabelsAsync(Guid deviceId, IReadOnlyList<ChannelReferenceRewrite> plan, List<ChannelRewriteRecord> records,
        CancellationToken cancellationToken)
    {
        foreach (var item in plan.Where(item => item.Reference.Kind == DeviceReferenceKind.ChannelLabel && item.Reference.CapabilityKey is not null)
                     .OrderBy(item => item.Reference.CapabilityKey, StringComparer.Ordinal).ThenBy(item => item.OldNumber))
        {
            var (key, oldNumber, newNumber) = (item.Reference.CapabilityKey!, item.OldNumber, item.NewNumber);
            var written = await db.WritingAsync(
                ChangeSet.Of(new Change(ChangeKind.Device, deviceId)),
                () => db.DeviceChannelLabels
                    .Where(label => label.LogicalDeviceId == deviceId && label.CapabilityKey == key && label.ChannelIndex == oldNumber)
                    .ExecuteUpdateAsync(update => update.SetProperty(label => label.ChannelIndex, newNumber), cancellationToken))
                .ConfigureAwait(false);
            if (written > 0) records.Add(new("device", deviceId, $"label:{key}:{oldNumber}", $"label:{key}:{newNumber}"));
        }
    }

    private async Task RewriteDraftsAsync(Guid deviceId, IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered,
        IReadOnlyList<CapabilityAvailabilityDescriptor?> perSource, IReadOnlyList<Guid> locked, List<ChannelRewriteRecord> records,
        CancellationToken cancellationToken)
    {
        if (locked.Count == 0) return;
        var result = await drafts.RewriteAsync(new ChannelRenumberReferenceMap(deviceId, renumbered, perSource), [deviceId], locked, cancellationToken)
            .ConfigureAwait(false);
        foreach (var reason in result.Skipped)
            logger.LogWarning("Renumber on device {DeviceId} left a workflow draft unchanged: {Reason}", deviceId, reason);
        records.AddRange(result.KeyChanges.Select(change => new ChannelRewriteRecord("workflow", change.WorkflowId,
            $"draft:{change.OldReference}", $"draft:{change.NewReference}")));
    }

    public static string Serialize(IReadOnlyList<ChannelRewriteRecord> records) => JsonSerializer.Serialize(
        records.Select(record => new { objectType = record.ObjectType, objectId = record.ObjectId, oldReference = record.OldReference,
            newReference = record.NewReference }));

    private static AuditEntry Audit(Guid deviceId, Guid eventId, ChannelRewriteRecord record, DateTimeOffset now) => new(Guid.NewGuid(), null,
        AuditEventType, record.ObjectType, $"Renumber moved {record.OldReference} to {record.NewReference}.",
        JsonSerializer.Serialize(new { DeviceId = deviceId, ModelEventId = eventId, record.ObjectType, record.ObjectId,
            record.OldReference, record.NewReference }), now);
}
