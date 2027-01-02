using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Helpers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed class CollapseRekey(ReeveDbContext db, IDeviceModelJobStore jobs, IWorkflowDraftRewriter drafts, IWorkflowInputDeclarations declarations,
    TimeProvider time, IBusinessEvents events)
{
    public const string EventOrigin = "collapse";

    public async Task<IReadOnlyList<CollapseResolvedSource>> ResolveAsync(CollapseRequest request, CancellationToken cancellationToken)
    {
        var ids = request.Replacements.Select(item => item.OldSourceId).Concat(request.ReplacedSourceIds).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return [];
        var pluginInstanceId = request.PluginInstanceId;
        var rows = await (from device in db.LogicalDevices.AsNoTracking()
            from source in device.Sources.Where(item => item.PluginInstanceId == pluginInstanceId && ids.Contains(item.ExternalId))
            join state in db.DeviceCurrentStates.AsNoTracking() on source.Id equals state.DeviceSourceId into states
            from state in states.DefaultIfEmpty()
            select new { DeviceId = device.Id, SourceCount = device.Sources.Count, SourceId = source.Id, source.ExternalId,
                Json = state == null ? null : state.CapabilityDescriptorJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row => new CollapseResolvedSource(new CollapseOldSource(row.ExternalId, row.SourceId, row.DeviceId,
            row.SourceCount, ChannelNumbersBySourceId(DeviceProjection.DeserializeAvailabilityDescriptor(row.Json))), row.Json)).ToList();
    }

    internal static IReadOnlyDictionary<string, int> ChannelNumbersBySourceId(CapabilityAvailabilityDescriptor? descriptor)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in (descriptor?.Capabilities ?? []).Where(item => item.Kind == CapabilityKind.Channel)
                     .SelectMany(item => item.Channels ?? []))
            if (channel.SourceId is { } id && !result.TryAdd(id, channel.Number)) ambiguous.Add(id);
        foreach (var id in ambiguous) result.Remove(id);
        return result;
    }

    public static CollapseNewDevice DescribeNew(Guid deviceId, string externalId, CapabilityAvailabilityDescriptor descriptor)
    {
        var channels = descriptor.Capabilities.FirstOrDefault(item => item.Kind == CapabilityKind.Channel);
        return new CollapseNewDevice(deviceId, externalId, channels?.Key,
            channels is null ? new HashSet<int>() : DeclaredChannelNumbersHelper.GetDeclaredNumbers(channels) ?? new HashSet<int>());
    }

    public async Task<DeviceModelCollapseResult?> ApplyAsync(CollapseRequest request, Guid newDeviceId, Guid newSourceId,
        CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
        var plan = CollapsePlanner.Plan(DescribeNew(newDeviceId, request.NewSourceExternalId, descriptor), request.Replacements,
            request.ReplacedSourceIds, resolved.ToDictionary(item => item.Source.ExternalId, item => item.Source, StringComparer.Ordinal));
        if (plan.IsEmpty) return null;

        DeviceModelGate.DiscardUnchangedAggregates(db);
        var carried = plan.Devices.Select(device => device.OldDeviceId).Where(plan.Carries).ToList();
        var automationIds = await AutomationsReferencingAsync(carried, cancellationToken).ConfigureAwait(false);
        var draftCandidates = await drafts.CandidatesAsync(carried, cancellationToken).ConfigureAwait(false);
        await using var automationWrite = await AutomationRowWrite.BeginAsync(db, automationIds, cancellationToken, async () =>
        {
            if (carried.Count > 0) await DeviceModelLock.TakeAsync(db, cancellationToken).ConfigureAwait(false);
            foreach (var id in plan.Devices.Select(device => device.OldDeviceId).Append(newDeviceId).Distinct().Order())
                await db.Database.ExecuteSqlAsync($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR NO KEY UPDATE", cancellationToken)
                    .ConfigureAwait(false);
            var oldDeviceIds = plan.Devices.Select(device => device.OldDeviceId).ToArray();
            await db.Database.ExecuteSqlAsync(
                $"""
                SELECT 1 FROM automation.helpers WHERE "AttachedToLogicalDeviceId" = ANY({oldDeviceIds})
                ORDER BY "Id" FOR NO KEY UPDATE
                """,
                cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var oldJson = resolved.ToDictionary(item => item.Source.SourceId, item => item.DescriptorJson);
        var state = new RewriteState(await AccessCarry.LoadAsync(db, newDeviceId, cancellationToken).ConfigureAwait(false),
            await db.DeviceCloudExposures.SingleOrDefaultAsync(row => row.LogicalDeviceId == newDeviceId, cancellationToken).ConfigureAwait(false));
        state.Ignored.AddRange(await RewriteInputBindingsAsync(plan, carried, automationIds, now, cancellationToken).ConfigureAwait(false));
        var draftsRewritten = await drafts.RewriteAsync(plan, carried, draftCandidates, cancellationToken).ConfigureAwait(false);
        state.Ignored.AddRange(draftsRewritten.Skipped);
        var releasedIds = plan.Devices.SelectMany(device => device.RemovedSources).Select(source => source.SourceId).ToList();
        await CollapseStuckAlerts.NoteSourcesAsync(db, events, db.DeviceSources.Where(source => releasedIds.Contains(source.Id)),
            cancellationToken, newSourceId).ConfigureAwait(false);
        var retired = new List<Guid>();
        var removed = new List<CollapseRemovedSource>();
        foreach (var devicePlan in plan.Devices)
        {
            var old = await db.LogicalDevices.Include(device => device.Sources).ThenInclude(source => source.CurrentState)
                .SingleAsync(device => device.Id == devicePlan.OldDeviceId, cancellationToken).ConfigureAwait(false);
            if (old.UpdatedAtUtc > now) now = old.UpdatedAtUtc;
            var plannedSources = devicePlan.RemovedSources.Max(source => source.DeviceSourceCount);
            if (old.Sources.Count != plannedSources)
                throw new InvalidOperationException($"Device {old.Id} changed its sources while the collapse was locking.");
            if (devicePlan.RetireDevice && plan.Carries(old.Id))
                await RewriteReferencesAsync(plan, old, now, state, cancellationToken).ConfigureAwait(false);
            await ReleaseRemovedSourcesAsync(devicePlan, old, newDeviceId, oldJson, now, removed, cancellationToken).ConfigureAwait(false);
            if (old.IsRetired) retired.Add(old.Id);
        }
        await state.Access.StageAsync(db, cancellationToken).ConfigureAwait(false);

        var eventId = Guid.NewGuid();
        var deltas = plan.Devices.SelectMany(device => device.Mappings).Select(mapping => mapping.NewChannelNumber).Distinct().Order()
            .Select(number => new DescriptorDelta(DescriptorDeltaKind.ChannelAdded, DescriptorDeltaCategory.Breaking, plan.NewChannelCapabilityKey, null, number))
            .ToList();
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, newDeviceId, newSourceId, EventOrigin, "Breaking", null,
            JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options),
            JsonSerializer.Serialize(deltas, CapabilityDescriptorSerialization.Options), now));
        await jobs.EnqueueRevalidateInTransactionAsync(newDeviceId, eventId, null, cancellationToken).ConfigureAwait(false);
        if (retired.Count > 0)
            await HelperReferenceAlerts.NoteDevicesAsync(db, events, [.. retired, newDeviceId], cancellationToken).ConfigureAwait(false);
        return new DeviceModelCollapseResult(newDeviceId, eventId, plan.Devices.Select(device => device.OldDeviceId).ToList(), retired,
            removed, plan.Ignored.Concat(state.Ignored).ToList()) { Mapped = plan.Devices, ExposureMovedFrom = state.ExposureMovedFrom };
    }

    private async Task ReleaseRemovedSourcesAsync(CollapseDevicePlan devicePlan, LogicalDevice old, Guid newDeviceId,
        IReadOnlyDictionary<Guid, JsonDocument?> oldJson, DateTimeOffset now, List<CollapseRemovedSource> removed,
        CancellationToken cancellationToken)
    {
        foreach (var removedSource in devicePlan.RemovedSources)
        {
            await RecordSourceRemovedAsync(old.Id, removedSource.SourceId, oldJson.GetValueOrDefault(removedSource.SourceId), now, cancellationToken)
                .ConfigureAwait(false);
            db.DeviceSources.Remove(old.ReleaseReplacedSource(removedSource.SourceId, newDeviceId, now));
            removed.Add(new CollapseRemovedSource(removedSource.ExternalId, removedSource.SourceId));
        }
    }

    private async Task RecordSourceRemovedAsync(Guid deviceId, Guid sourceId, JsonDocument? descriptorJson, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = Guid.NewGuid();
        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(descriptorJson);
        var oldJson = descriptor is null ? null : JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, deviceId, sourceId, "source-removed", "Breaking", oldJson, null, "[]", now));
        await jobs.EnqueueRevalidateInTransactionAsync(deviceId, eventId, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<Guid>> AutomationsReferencingAsync(IReadOnlyList<Guid> oldIds, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid>();
        foreach (var oldId in oldIds)
        {
            var probe = JsonSerializer.Serialize(new { deviceId = oldId });
            ids.UnionWith(await db.AutomationTriggers.AsNoTracking().Where(trigger => EF.Functions.JsonContains(trigger.ConfigurationJson, probe))
                .Select(trigger => trigger.AutomationId).ToListAsync(cancellationToken).ConfigureAwait(false));
            ids.UnionWith(await BindingsMentioning(oldId).Select(automation => automation.Id).ToListAsync(cancellationToken).ConfigureAwait(false));
        }
        return ids.ToList();
    }

    private IQueryable<Automation> BindingsMentioning(Guid oldId)
    {
        var pattern = $"%{oldId:D}%";
        return db.Automations.Where(automation => automation.InputParametersJson != null && EF.Functions.ILike(automation.InputParametersJson, pattern));
    }

    private async Task<IReadOnlyList<string>> RewriteInputBindingsAsync(CollapsePlan plan, IReadOnlyList<Guid> oldIds,
        IReadOnlyList<Guid> lockedIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var skipped = new List<string>();
        var automations = new Dictionary<Guid, Automation>();
        foreach (var oldId in oldIds)
            foreach (var automation in await BindingsMentioning(oldId).OrderBy(item => item.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
                if (lockedIds.Contains(automation.Id)) automations[automation.Id] = automation;
                else skipped.Add($"automation {automation.Id}: gained a reference to a replaced device while the collapse was locking and was not rewritten");
        if (automations.Count == 0) return skipped;
        var parameters = await declarations.PropertyParametersAsync(automations.Values.Select(item => item.WorkflowId).Distinct().ToList(), cancellationToken)
            .ConfigureAwait(false);
        foreach (var automation in automations.Values.OrderBy(item => item.Id))
            if (parameters.TryGetValue(automation.WorkflowId, out var names)
                && InputBindingRewrite.Rewrite(automation.InputParametersJson, names, plan) is { } rewritten)
                automation.RewriteInputsForHost(rewritten, now);
        return skipped;
    }

    private async Task RewriteReferencesAsync(CollapsePlan plan, LogicalDevice old, DateTimeOffset now, RewriteState state,
        CancellationToken cancellationToken)
    {
        var oldId = old.Id;
        var newId = plan.NewDeviceId;

        await MoveSceneActionsAsync(plan, oldId, newId, state, cancellationToken).ConfigureAwait(false);
        await RewriteTriggersAsync(plan, oldId, cancellationToken).ConfigureAwait(false);

        await DeviceReferenceMoves.RewriteDashboardsAsync(db, oldId, json => CollapseDashboardRewrite.Rewrite(json, oldId, plan), now, cancellationToken)
            .ConfigureAwait(false);

        await MoveLabelsAsync(plan, oldId, newId, cancellationToken).ConfigureAwait(false);

        var stayHelpers = await DeviceReferenceMoves.MoveAttachedHelpersAsync(db, oldId, newId, now, cancellationToken).ConfigureAwait(false);
        foreach (var helper in stayHelpers) state.Ignored.Add($"helper '{helper.Name}' ({helper.Id}) stays on retired device {oldId}: the new device already has a helper of that name.");

        await MoveExposureAsync(oldId, newId, now, state, cancellationToken).ConfigureAwait(false);

        if (old.RoomId is { } roomId)
            await db.WritingAsync(
                ChangeSet.Of(new Change(ChangeKind.Device, newId)),
                () => db.LogicalDevices.Where(device => device.Id == newId && device.RoomId == null)
                    .ExecuteUpdateAsync(update => update.SetProperty(device => device.RoomId, roomId), cancellationToken)).ConfigureAwait(false);

        if (old.CriticalCapabilityKeysJson is { } criticalJson)
            await CarryCriticalKeysAsync(plan, oldId, newId, criticalJson, cancellationToken).ConfigureAwait(false);

        await state.Access.CarryAsync(db, oldId, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task MoveSceneActionsAsync(CollapsePlan plan, Guid oldId, Guid newId, RewriteState state, CancellationToken cancellationToken)
    {
        foreach (var dropped in await DeviceReferenceMoves.MoveSceneActionsAsync(db, oldId, newId, key => plan.MapKey(oldId, key), cancellationToken)
                     .ConfigureAwait(false))
            state.Ignored.Add($"scene {dropped.SceneId}: action {dropped.ActionId} of retired device {oldId} was dropped: the new device already has an action for '{dropped.CapabilityKey}' in that scene.");
    }

    private async Task RewriteTriggersAsync(CollapsePlan plan, Guid oldId, CancellationToken cancellationToken)
    {
        var probe = JsonSerializer.Serialize(new { deviceId = oldId });
        var triggers = await db.AutomationTriggers.AsNoTracking()
            .Where(trigger => EF.Functions.JsonContains(trigger.ConfigurationJson, probe))
            .Select(trigger => new { trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var trigger in triggers)
            if (CollapseTriggerRewrite.Rewrite(trigger.ConfigurationJson, trigger.TriggerTypeId.Equals("DeviceEvent", StringComparison.OrdinalIgnoreCase),
                    oldId, plan) is { } rewritten)
                await db.AutomationTriggers.Where(item => item.Id == trigger.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.ConfigurationJson, rewritten), cancellationToken).ConfigureAwait(false);
    }

    private async Task MoveLabelsAsync(CollapsePlan plan, Guid oldId, Guid newId, CancellationToken cancellationToken)
    {
        var labels = await db.DeviceChannelLabels.AsNoTracking().Where(label => label.LogicalDeviceId == oldId)
            .OrderBy(label => label.ChannelIndex).ThenBy(label => label.Id).Select(label => new { label.Id, label.CapabilityKey, label.ChannelIndex }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var label in labels)
        {
            if (plan.MapLabel(oldId, label.CapabilityKey, label.ChannelIndex) is not var (labelKey, labelIndex)) continue;
            var taken = await db.DeviceChannelLabels.AnyAsync(item => item.LogicalDeviceId == newId && item.CapabilityKey == labelKey
                && item.ChannelIndex == labelIndex, cancellationToken).ConfigureAwait(false);
            if (taken) continue;
            await db.WritingAsync(
                    ChangeSet.Of(new Change(ChangeKind.Device, oldId), new Change(ChangeKind.Device, newId)),
                    () => db.DeviceChannelLabels.Where(item => item.Id == label.Id)
                        .ExecuteUpdateAsync(update => update.SetProperty(item => item.LogicalDeviceId, newId)
                            .SetProperty(item => item.CapabilityKey, labelKey).SetProperty(item => item.ChannelIndex, labelIndex), cancellationToken))
                .ConfigureAwait(false);
        }
    }

    private async Task MoveExposureAsync(Guid oldId, Guid newId, DateTimeOffset now, RewriteState state, CancellationToken cancellationToken)
    {
        var exposure = await db.DeviceCloudExposures.AsNoTracking().SingleOrDefaultAsync(row => row.LogicalDeviceId == oldId, cancellationToken).ConfigureAwait(false);
        if (exposure is null) return;
        if (state.NewExposure is null || (!MatterBridgeIntegrationService.ReadExposed(state.NewExposure.MetadataJson)
                && MatterBridgeIntegrationService.ReadExposed(exposure.MetadataJson)))
        {
            var metadata = exposure.MetadataJson is null ? null : JsonDocument.Parse(exposure.MetadataJson.RootElement.GetRawText());
            if (state.NewExposure is null)
            {
                state.NewExposure = new DeviceCloudExposure(newId, exposure.PluginInstanceId, metadata, now);
                db.DeviceCloudExposures.Add(state.NewExposure);
            }
            else state.NewExposure.Update(exposure.PluginInstanceId, metadata, now);
        }
        await db.DeviceCloudExposures.Where(row => row.LogicalDeviceId == oldId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        state.ExposureMovedFrom.Add(oldId);
    }

    private async Task CarryCriticalKeysAsync(CollapsePlan plan, Guid oldId, Guid newId, string criticalJson, CancellationToken cancellationToken)
    {
        var carried = CarriedCriticalKeys(criticalJson, plan, oldId);
        if (carried.Count == 0) return;
        var current = await db.LogicalDevices.AsNoTracking().Where(device => device.Id == newId)
            .Select(device => device.CriticalCapabilityKeysJson).SingleAsync(cancellationToken).ConfigureAwait(false);
        var merged = JsonSerializer.Serialize((current is null ? [] : JsonSerializer.Deserialize<string[]>(current) ?? [])
            .Concat(carried).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        await db.WritingAsync(
            ChangeSet.Of(new Change(ChangeKind.Device, newId)),
            () => db.LogicalDevices.Where(device => device.Id == newId)
                .ExecuteUpdateAsync(update => update.SetProperty(device => device.CriticalCapabilityKeysJson, merged), cancellationToken))
            .ConfigureAwait(false);
    }

    internal static IReadOnlyList<string> CarriedCriticalKeys(string criticalJson, CollapsePlan plan, Guid oldDeviceId)
    {
        try
        {
            return (JsonSerializer.Deserialize<string[]>(criticalJson) ?? []).Select(key => plan.MapKey(oldDeviceId, key)).OfType<string>().ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class RewriteState(AccessCarry access, DeviceCloudExposure? newExposure)
    {
        public AccessCarry Access { get; } = access;
        public List<Guid> ExposureMovedFrom { get; } = [];
        public List<string> Ignored { get; } = [];
        public DeviceCloudExposure? NewExposure { get; set; } = newExposure;
    }

    private sealed class AccessCarry(Guid newDeviceId, Dictionary<Guid, DeviceAccessOverride> overrides,
        Dictionary<Guid, List<CollapseWindow>> windows, HashSet<Guid> savedWindowUsers)
    {
        private readonly List<DeviceAccessOverride> added = [];
        private readonly HashSet<Guid> replacedSaved = [];
        private readonly Dictionary<Guid, List<CollapseWindow>> addedWindows = [];

        public static async Task<AccessCarry> LoadAsync(ReeveDbContext db, Guid newDeviceId, CancellationToken cancellationToken)
        {
            var saved = (await db.DeviceAccessTimeWindows.AsNoTracking().Where(row => row.LogicalDeviceId == newDeviceId)
                .ToListAsync(cancellationToken).ConfigureAwait(false)).GroupBy(row => row.UserId)
                .ToDictionary(group => group.Key, group => group.Select(row => new CollapseWindow(row.DayOfWeek, row.StartTime, row.EndTime)).ToList());
            return new(newDeviceId,
                (await db.DeviceAccessOverrides.Where(row => row.LogicalDeviceId == newDeviceId).ToListAsync(cancellationToken).ConfigureAwait(false))
                    .ToDictionary(row => row.UserId),
                saved, saved.Keys.ToHashSet());
        }

        public async Task CarryAsync(ReeveDbContext db, Guid oldDeviceId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            foreach (var row in await db.DeviceAccessOverrides.AsNoTracking().Where(item => item.LogicalDeviceId == oldDeviceId)
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (overrides.TryGetValue(row.UserId, out var existing))
                {
                    if (row.Mode < existing.Mode) existing.SetMode(row.Mode, now);
                    continue;
                }
                var created = new DeviceAccessOverride(row.UserId, newDeviceId, row.Mode, now);
                overrides[row.UserId] = created;
                added.Add(created);
            }
            foreach (var group in (await db.DeviceAccessTimeWindows.AsNoTracking().Where(item => item.LogicalDeviceId == oldDeviceId)
                         .ToListAsync(cancellationToken).ConfigureAwait(false)).GroupBy(item => item.UserId))
            {
                var candidate = group.Select(row => new CollapseWindow(row.DayOfWeek, row.StartTime, row.EndTime)).ToList();
                if (windows.TryGetValue(group.Key, out var current)
                    && CollapseWindow.AllowedMinutes(candidate) >= CollapseWindow.AllowedMinutes(current)) continue;
                if (savedWindowUsers.Contains(group.Key) && !addedWindows.ContainsKey(group.Key)) replacedSaved.Add(group.Key);
                windows[group.Key] = candidate;
                addedWindows[group.Key] = candidate;
            }
        }

        public async Task StageAsync(ReeveDbContext db, CancellationToken cancellationToken)
        {
            db.DeviceAccessOverrides.AddRange(added);
            foreach (var userId in replacedSaved)
                await db.DeviceAccessTimeWindows.Where(row => row.LogicalDeviceId == newDeviceId && row.UserId == userId)
                    .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (userId, rows) in addedWindows)
                db.DeviceAccessTimeWindows.AddRange(rows.Select(row =>
                    new DeviceAccessTimeWindow(Guid.NewGuid(), userId, newDeviceId, row.Day, row.Start, row.End)));
        }
    }
}

internal sealed record CollapseResolvedSource(CollapseOldSource Source, JsonDocument? DescriptorJson);
