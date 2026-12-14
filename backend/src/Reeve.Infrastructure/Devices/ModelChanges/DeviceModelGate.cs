using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceModelGate(
    ReeveDbContext db,
    IDeviceModelJobStore jobs,
    IDeviceModelJobSignal signal,
    IWorkflowDraftRewriter drafts,
    IWorkflowInputDeclarations declarations,
    IDeviceRehomeAnnouncer rehomeAnnouncer,
    IDeviceExposureAnnouncer exposureAnnouncer,
    Reeve.Cluster.IChangeLog changeLog,
    TimeProvider time,
    ILogger<DeviceModelGate> logger) : IDeviceModelGate
{
    internal static CapabilityAvailabilityDescriptor? SelectDescriptorForPersistence(
        JsonDocument? storedJson, CapabilityAvailabilityDescriptor candidate, ModelChangePathResult path)
    {
        if (path.Kind is not ModelChangePathKind.Unchanged) return candidate;
        var raw = CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(storedJson);
        return raw is not null
            && string.Equals(
                JsonSerializer.Serialize(raw, CapabilityDescriptorSerialization.Options),
                JsonSerializer.Serialize(candidate, CapabilityDescriptorSerialization.Options),
                StringComparison.Ordinal)
                ? null
                : candidate;
    }

    public async Task LockForModelChangeAsync(IReadOnlyCollection<Guid> sourceIds, IReadOnlyCollection<Guid> deviceIds,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Model locks must be taken inside the caller's transaction.");
        var sources = sourceIds.Distinct().Order().ToList();
        foreach (var sourceId in sources) await LockSourceAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var owners = sources.Count == 0
            ? []
            : await db.LogicalDevices.AsNoTracking()
                .Where(device => device.Sources.Any(item => sources.Contains(item.Id)))
                .Select(device => device.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var deviceId in owners.Concat(deviceIds).Distinct().Order())
            await LockDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordSourceRemovedInTransactionAsync(Guid deviceId, Guid sourceId, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Source removal events must share the removal transaction.");
        await LockSourceAsync(sourceId, cancellationToken).ConfigureAwait(false);
        await LockDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        await RecordSourceRemovedEventAsync(deviceId, sourceId, cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordSourceRemovedEventAsync(Guid deviceId, Guid sourceId, CancellationToken cancellationToken)
    {
        var current = await (from device in db.LogicalDevices.AsNoTracking()
            from source in device.Sources.Where(item => item.Id == sourceId)
            join state in db.DeviceCurrentStates.AsNoTracking() on source.Id equals state.DeviceSourceId into states
            from state in states.DefaultIfEmpty()
            select new { device.Id, device.DeviceType, Json = state == null ? null : state.CapabilityDescriptorJson })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (current is null) throw new InvalidOperationException($"Device source {sourceId} no longer exists.");
        if (current.Id != deviceId) throw new InvalidOperationException($"Device source {sourceId} changed owner while locked.");
        var currentJson = current.Json;
        var oldDescriptor = DeviceProjection.DeserializeAvailabilityDescriptor(currentJson);
        var eventId = Guid.NewGuid();
        var oldJson = oldDescriptor is null ? null : JsonSerializer.Serialize(oldDescriptor, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, current.Id, sourceId, "source-removed", "Breaking",
            oldJson, null, "[]", time.GetUtcNow()));
        await jobs.EnqueueRevalidateInTransactionAsync(current.Id, eventId, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RecordSourceAttachedInTransactionAsync(Guid deviceId, Guid sourceId, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Source attach events must share the attach transaction.");
        await LockSourceAsync(sourceId, cancellationToken).ConfigureAwait(false);
        await LockDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        var json = await db.DeviceCurrentStates.AsNoTracking().Where(state => state.DeviceSourceId == sourceId)
            .Select(state => state.CapabilityDescriptorJson).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (DeviceProjection.DeserializeAvailabilityDescriptor(json) is not { } descriptor) return false;
        var eventId = Guid.NewGuid();
        var newJson = JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, deviceId, sourceId, "source-attached", "Additive",
            null, newJson, "[]", time.GetUtcNow()));
        await jobs.EnqueueRevalidateInTransactionAsync(deviceId, eventId, null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<DeviceModelGateResult> ApplyAsync(Guid sourceId, ModelChangeOrigin origin,
        CapabilityAvailabilityDescriptor incomingDescriptor, CancellationToken cancellationToken)
        => await ApplyCoreAsync(sourceId, origin, incomingDescriptor, null, null, cancellationToken).ConfigureAwait(false);

    public async Task<DeviceModelGateResult> ApplyRedescribeAsync(Guid sourceId,
        CapabilityAvailabilityDescriptor incomingDescriptor, Guid jobId, CancellationToken cancellationToken)
        => await ApplyCoreAsync(sourceId, ModelChangeOrigin.Rediscover, incomingDescriptor, jobId, null, cancellationToken).ConfigureAwait(false);

    public async Task<DeviceModelGateResult> ApplyCollapsingAsync(Guid sourceId, ModelChangeOrigin origin,
        CapabilityAvailabilityDescriptor incomingDescriptor, CollapseRequest collapse, Guid? redescribeJobId,
        CancellationToken cancellationToken)
        => await ApplyCoreAsync(sourceId, origin, incomingDescriptor, redescribeJobId, collapse, cancellationToken).ConfigureAwait(false);

    private async Task<DeviceModelGateResult> ApplyCoreAsync(Guid sourceId, ModelChangeOrigin origin,
        CapabilityAvailabilityDescriptor incomingDescriptor, Guid? redescribeJobId, CollapseRequest? collapse,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var handover = ConfigWrite.Adopt(transaction);
        var appends = new ModelChangeEntries();
        var rekey = new CollapseRekey(db, jobs, drafts, declarations, appends, time);
        var replaced = collapse is null ? [] : await rekey.ResolveAsync(collapse, cancellationToken).ConfigureAwait(false);
        foreach (var id in replaced.Select(item => item.Source.SourceId).Append(sourceId).Distinct().Order())
            await LockSourceAsync(id, cancellationToken).ConfigureAwait(false);

        var (deviceId, logicalType) = await LoadOwnerAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var candidateId = await FindReturnCandidateAsync(sourceId, logicalType, incomingDescriptor.DeviceType, cancellationToken).ConfigureAwait(false);
        await LockDevicesAsync(deviceId, candidateId, replaced, cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadSnapshotAsync(sourceId, deviceId, cancellationToken).ConfigureAwait(false);
        candidateId = await ConfirmReturnCandidateAsync(candidateId, sourceId, incomingDescriptor.DeviceType, cancellationToken).ConfigureAwait(false);
        var rawStoredJson = snapshot.RawJson;
        var stored = DeviceProjection.DeserializeAvailabilityDescriptor(rawStoredJson);
        logicalType = ParseDeviceType(snapshot.DeviceType);
        var decision = ClassifyReport(stored, incomingDescriptor, logicalType, snapshot.SourceCount, candidateId is not null);
        var matched = decision.MatchedDescriptor;
        var diff = decision.Diff;
        var rehomePlan = decision.RehomePlan;
        if (rehomePlan.Action is DeviceRehomeAction.RehomeToNew or DeviceRehomeAction.ReturnTo)
            return await ApplyRehomeAsync(snapshot, sourceId, origin, redescribeJobId, matched, stored, diff,
                rehomePlan, candidateId, collapse, appends, transaction, handover, cancellationToken).ConfigureAwait(false);
        var path = ModelChangePath.Decide(origin, stored is null, diff);
        var bridged = await IsBridgedAsync(path, snapshot, cancellationToken).ConfigureAwait(false);
        var annotation = ExposureAnnotator.Annotate(stored, matched, logicalType, snapshot.Device, snapshot.Device, path.Kind, bridged, bridged);
        var typeAssigned = diff.Deltas.Any(delta => delta.Kind == DescriptorDeltaKind.DeviceTypeAssigned)
            && matched.DeviceType != DeviceType.Unknown;
        var (eventId, deltas, renumbered) = await PrepareRenumberAsync(snapshot, path, diff, replaced.Count, cancellationToken).ConfigureAwait(false);
        await PersistDescriptorAsync(snapshot.Source, rawStoredJson, matched, path, cancellationToken).ConfigureAwait(false);
        await RecordPathAsync(snapshot, path, origin, stored, matched, diff, eventId, deltas, renumbered, annotation, appends, cancellationToken)
            .ConfigureAwait(false);

        var collapsePre = collapse is null ? null : await PreReadCollapseAsync(snapshot.Device, replaced, cancellationToken).ConfigureAwait(false);
        var collapsed = collapse is null ? null
            : await rekey.ApplyAsync(collapse, snapshot.Device, snapshot.Source, matched, cancellationToken).ConfigureAwait(false);
        if (typeAssigned)
            await AssignDeviceTypeAsync(snapshot, matched, logicalType, appends, cancellationToken).ConfigureAwait(false);

        var settleQueued = await QueueSettleAsync(snapshot.Device, path, origin, collapsed, cancellationToken).ConfigureAwait(false);
        if (redescribeJobId is { } jobId)
            await CompleteRedescribeAsync(jobId, path, collapsed, eventId, cancellationToken).ConfigureAwait(false);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var announcements = await BuildAnnouncementsAsync(snapshot.Device, matched, logicalType, bridged, annotation, collapsed, collapsePre, appends,
            cancellationToken).ConfigureAwait(false);
        await appends.AppendAsync(transaction, changeLog, cancellationToken).ConfigureAwait(false);
        await handover.AppendAsync(changeLog, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (path.Kind is ModelChangePathKind.Structural or ModelChangePathKind.Passthrough || collapsed is not null || settleQueued) signal.Pulse();
        foreach (var announcement in announcements) await exposureAnnouncer.AnnounceAsync(announcement, CancellationToken.None).ConfigureAwait(false);
        return new(path.Kind, eventId, matched, path.ChangedKeys) { Collapse = collapsed };
    }

    private async Task LockDevicesAsync(Guid deviceId, Guid? candidateId, IReadOnlyList<CollapseResolvedSource> replaced,
        CancellationToken cancellationToken)
    {
        foreach (var id in new[] { deviceId }.Concat(candidateId is { } candidate ? [candidate] : [])
                     .Concat(replaced.Select(item => item.Source.DeviceId)).Distinct().Order())
            await LockDeviceAsync(id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsBridgedAsync(ModelChangePathResult path, GateSnapshot snapshot, CancellationToken cancellationToken) =>
        path.Kind is ModelChangePathKind.Structural or ModelChangePathKind.Passthrough
            && await GateExposure.IsExposedAsync(db, snapshot.Device, cancellationToken).ConfigureAwait(false)
            && await GateExposure.IsActiveSourceAsync(db, snapshot.Device, snapshot.Source, snapshot.SourceCount, cancellationToken).ConfigureAwait(false);

    private async Task<(Guid? EventId, string? Deltas, IReadOnlyDictionary<ChannelRenumberKey, int?> Renumbered)> PrepareRenumberAsync(
        GateSnapshot snapshot, ModelChangePathResult path, DescriptorDiffResult diff, int replacedCount, CancellationToken cancellationToken)
    {
        Guid? eventId = path.Kind == ModelChangePathKind.Structural ? Guid.NewGuid() : null;
        var deltas = eventId is null ? null : JsonSerializer.Serialize(diff.Deltas, CapabilityDescriptorSerialization.Options);
        var renumbered = deltas is null || replacedCount > 0 ? new Dictionary<ChannelRenumberKey, int?>()
            : ChannelRenumberMapReader.Read(deltas, eventId!.Value, null);
        if (renumbered.Values.Any(number => number is not null))
            await DeviceModelAdvisoryLocks.AcquireAsync(db, [snapshot.Device], cancellationToken).ConfigureAwait(false);
        return (eventId, deltas, renumbered);
    }

    private async Task<bool> QueueSettleAsync(Guid deviceId, ModelChangePathResult path, ModelChangeOrigin origin,
        DeviceModelCollapseResult? collapsed, CancellationToken cancellationToken)
    {
        var settleQueued = collapsed is null && SettleScanEligibility.IsTriggeringReport(path.Kind, origin)
            && await SettleScanEligibility.ShouldSettleAsync(db, deviceId, cancellationToken).ConfigureAwait(false);
        if (settleQueued) await jobs.EnqueueSettleInTransactionAsync(deviceId, cancellationToken).ConfigureAwait(false);
        return settleQueued;
    }

    private async Task<List<DeviceExposureAnnouncement>> BuildAnnouncementsAsync(Guid deviceId, CapabilityAvailabilityDescriptor matched,
        DeviceType logicalType, bool bridged, ExposureAnnotation annotation, DeviceModelCollapseResult? collapsed, CollapsePreRead? collapsePre,
        ModelChangeEntries appends, CancellationToken cancellationToken)
    {
        var effectiveType = matched.DeviceType != DeviceType.Unknown ? matched.DeviceType : logicalType;
        var structural = bridged ? await ExposureAnnouncementAsync(deviceId, annotation, cancellationToken).ConfigureAwait(false) : null;
        var announcements = collapsed is not null && collapsePre is not null
            ? await CollapseAnnouncementsAsync(deviceId, collapsed, collapsePre, matched with { DeviceType = effectiveType }, structural, cancellationToken)
                .ConfigureAwait(false)
            : structural is null ? [] : [structural];
        AppendBridgeEntries(appends, announcements);
        return announcements;
    }

    private async Task<(Guid DeviceId, DeviceType Type)> LoadOwnerAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        var owner = await db.LogicalDevices.AsNoTracking()
            .Where(device => device.Sources.Any(item => item.Id == sourceId))
            .Select(device => new { device.Id, device.DeviceType, SourceCount = device.Sources.Count })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var deviceId = owner?.Id ?? Guid.Empty;
        if (deviceId == Guid.Empty) throw new InvalidOperationException($"Device source {sourceId} no longer exists.");
        return (deviceId, ParseDeviceType(owner!.DeviceType));
    }

    private async Task<Guid?> FindReturnCandidateAsync(Guid sourceId, DeviceType logicalType, DeviceType incomingType,
        CancellationToken cancellationToken)
    {
        if (incomingType == DeviceType.Unknown || logicalType == incomingType) return null;
        return await ReturnTargets(sourceId, incomingType).Select(device => (Guid?)device.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<GateSnapshot> LoadSnapshotAsync(Guid sourceId, Guid deviceId, CancellationToken cancellationToken)
    {
        var snapshot = await (from device in db.LogicalDevices.AsNoTracking()
            from source in device.Sources.Where(item => item.Id == sourceId)
            join state in db.DeviceCurrentStates.AsNoTracking() on source.Id equals state.DeviceSourceId into states
            from state in states.DefaultIfEmpty()
            select new GateSnapshot(device.Id, device.DeviceType, source.Id, device.Sources.Count,
                state == null ? null : state.CapabilityDescriptorJson))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Device source {sourceId} no longer exists.");
        if (snapshot.Device != deviceId) throw new InvalidOperationException($"Device source {sourceId} changed owner while locked.");
        return snapshot;
    }

    private async Task<Guid?> ConfirmReturnCandidateAsync(Guid? candidateId, Guid sourceId, DeviceType incomingType,
        CancellationToken cancellationToken)
    {
        if (candidateId is not { } candidateIdValue) return candidateId;
        var stillCandidate = await ReturnTargets(sourceId, incomingType)
            .AnyAsync(device => device.Id == candidateIdValue, cancellationToken).ConfigureAwait(false);
        return stillCandidate ? candidateId : null;
    }

    private async Task PersistDescriptorAsync(Guid sourceId, JsonDocument? rawStoredJson, CapabilityAvailabilityDescriptor matched,
        ModelChangePathResult path, CancellationToken cancellationToken)
    {
        if (SelectDescriptorForPersistence(rawStoredJson, matched, path) is not { } descriptorToPersist) return;
        var document = JsonSerializer.SerializeToDocument(descriptorToPersist, CapabilityDescriptorSerialization.Options);
        var updated = await db.DeviceCurrentStates.Where(state => state.DeviceSourceId == sourceId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(state => state.CapabilityDescriptorJson, document)
                .SetProperty(state => state.LastSeenAtUtc, time.GetUtcNow()), cancellationToken)
            .ConfigureAwait(false);
        if (updated == 0)
            db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, time.GetUtcNow(),
                time.GetUtcNow(), capabilityDescriptorJson: document));
    }

    private async Task RecordPathAsync(GateSnapshot snapshot, ModelChangePathResult path, ModelChangeOrigin origin,
        CapabilityAvailabilityDescriptor? stored, CapabilityAvailabilityDescriptor matched, DescriptorDiffResult diff,
        Guid? eventId, string? deltas, IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered, ExposureAnnotation annotation,
        ModelChangeEntries appends, CancellationToken cancellationToken)
    {
        if (path.Kind == ModelChangePathKind.Structural)
        {
            var oldJson = stored is null ? null : JsonSerializer.Serialize(stored, CapabilityDescriptorSerialization.Options);
            var newJson = JsonSerializer.Serialize(matched, CapabilityDescriptorSerialization.Options);
            var now = time.GetUtcNow();
            var rewrites = await RewriteRenumberedAsync(snapshot, eventId!.Value, matched, renumbered, now, appends, cancellationToken).ConfigureAwait(false);
            db.DeviceModelEvents.Add(new DeviceModelEvent(eventId.Value, snapshot.Device, snapshot.Source,
                OriginName(origin), diff.Classification.ToString(), oldJson, newJson, deltas!, now,
                ChannelRenumberRewrite.Serialize(rewrites), ExposureAnnotationJson.Serialize(annotation)));
            await jobs.EnqueueRevalidateInTransactionAsync(snapshot.Device, eventId, null, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (path.Kind == ModelChangePathKind.Passthrough)
        {
            await jobs.EnqueueRevalidateInTransactionAsync(snapshot.Device, null, path.ChangedKeys, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task AssignDeviceTypeAsync(GateSnapshot snapshot, CapabilityAvailabilityDescriptor matched, DeviceType logicalType,
        ModelChangeEntries appends, CancellationToken cancellationToken)
    {
        var typeName = matched.DeviceType.ToString();
        var changed = 0;
        var excluded = LogicalDevice.ExcludedFromAverageTemperatureByDefault(typeName);
        if (logicalType == DeviceType.Unknown)
            changed += await db.LogicalDevices.Where(device => device.Id == snapshot.Device).AppendedToChangeLog()
                .ExecuteUpdateAsync(update => update.SetProperty(device => device.DeviceType, typeName)
                    .SetProperty(device => device.ExcludeFromAverageTemperature, device => device.ExcludeFromAverageTemperature || excluded),
                    cancellationToken)
                .ConfigureAwait(false);

        changed += await db.DeviceSources.Where(source => source.Id == snapshot.Source && source.DeviceType != typeName)
            .ExecuteUpdateAsync(update => update.SetProperty(source => source.DeviceType, typeName), cancellationToken)
            .ConfigureAwait(false);
        if (changed > 0) appends.Device(snapshot.Device);
    }

    private async Task CompleteRedescribeAsync(Guid jobId, ModelChangePathResult path, DeviceModelCollapseResult? collapsed,
        Guid? eventId, CancellationToken cancellationToken)
    {
        var applied = path.Kind == ModelChangePathKind.Structural || collapsed is not null;
        await jobs.TryCompleteRedescribeAsync(jobId, applied ? DeviceModelJobStates.Applied : DeviceModelJobStates.Unchanged, null,
            applied ? eventId ?? collapsed?.EventId : null, cancellationToken).ConfigureAwait(false);
    }

    private static void AppendBridgeEntries(ModelChangeEntries appends, IEnumerable<DeviceExposureAnnouncement> announcements)
    {
        foreach (var announcement in announcements.Where(item => item.NotifyBridge)) appends.Exposure(announcement.DeviceId);
    }

    private async Task<IReadOnlyList<ChannelRewriteRecord>> RewriteRenumberedAsync(GateSnapshot snapshot, Guid eventId,
        CapabilityAvailabilityDescriptor applied, IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered, DateTimeOffset now,
        ModelChangeEntries appends, CancellationToken cancellationToken)
    {
        if (!renumbered.Values.Any(number => number is not null)) return [];
        var others = await (from device in db.LogicalDevices.AsNoTracking().Where(item => item.Id == snapshot.Device)
            from source in device.Sources.Where(item => item.Id != snapshot.Source)
            join state in db.DeviceCurrentStates.AsNoTracking() on source.Id equals state.DeviceSourceId into states
            from state in states.DefaultIfEmpty()
            select state == null ? null : state.CapabilityDescriptorJson).ToListAsync(cancellationToken).ConfigureAwait(false);
        var perSource = others.Select(DeviceProjection.DeserializeAvailabilityDescriptor).Append(applied).ToList();
        return await new ChannelRenumberRewrite(db, drafts, logger, appends).ApplyAsync(snapshot.Device, eventId, renumbered, perSource, now, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<DeviceExposureAnnouncement?> ExposureAnnouncementAsync(Guid deviceId, ExposureAnnotation annotation,
        CancellationToken cancellationToken) =>
        new(deviceId, annotation.WarrantsAlert ? await DeviceNameAsync(deviceId, cancellationToken).ConfigureAwait(false) : "", annotation, false);

    private sealed record CollapsePreRead(bool OwnerExposed, IReadOnlySet<Guid> ReplacedExposed, IReadOnlySet<Guid> ReplacedLostActive);

    private async Task<CollapsePreRead> PreReadCollapseAsync(Guid owner, IReadOnlyList<CollapseResolvedSource> replaced, CancellationToken cancellationToken)
    {
        var exposed = new HashSet<Guid>();
        var lostActive = new HashSet<Guid>();
        foreach (var device in replaced.GroupBy(item => item.Source.DeviceId).Where(group => group.Key != owner))
        {
            if (!await GateExposure.IsExposedAsync(db, device.Key, cancellationToken).ConfigureAwait(false)) continue;
            exposed.Add(device.Key);
            foreach (var item in device)
                if (await GateExposure.IsActiveSourceAsync(db, device.Key, item.Source.SourceId, int.MaxValue, cancellationToken).ConfigureAwait(false))
                    lostActive.Add(device.Key);
        }
        return new(await GateExposure.IsExposedAsync(db, owner, cancellationToken).ConfigureAwait(false), exposed, lostActive);
    }

    private async Task<List<DeviceExposureAnnouncement>> CollapseAnnouncementsAsync(Guid owner, DeviceModelCollapseResult collapsed,
        CollapsePreRead pre, CapabilityAvailabilityDescriptor descriptor, DeviceExposureAnnouncement? structural,
        CancellationToken cancellationToken)
    {
        var announcements = new List<DeviceExposureAnnouncement>();
        var movedFrom = collapsed.ExposureMovedFrom.Where(pre.ReplacedExposed.Contains).ToHashSet();
        var retired = collapsed.RetiredDeviceIds.ToHashSet();
        AddReplacedBridgeAnnouncements(announcements, pre, retired, movedFrom);
        var ownerExposed = await GateExposure.IsExposedAsync(db, owner, cancellationToken).ConfigureAwait(false);
        var lostAway = pre.ReplacedExposed.Where(id => retired.Contains(id) || movedFrom.Contains(id)).Order().ToList();
        if (ownerExposed && (pre.OwnerExposed ? lostAway.Count > 0 : movedFrom.Count > 0))
        {
            var annotation = pre.OwnerExposed
                ? CollapsedAwayAnnotation(collapsed, lostAway, descriptor, structural)
                : ExposureAnnotator.ForCollapse(descriptor, owner);
            if (ExposureAnnotationJson.Serialize(annotation) is { } json && collapsed.EventId is { } eventId)
                await db.DeviceModelEvents.Where(item => item.Id == eventId)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.Exposure, json), cancellationToken).ConfigureAwait(false);
            announcements.Add(new(owner, annotation.WarrantsAlert ? await DeviceNameAsync(owner, cancellationToken).ConfigureAwait(false) : "", annotation, true));
        }
        else if (structural is not null) announcements.Add(structural);
        else if (ownerExposed) announcements.Add(DeviceExposureAnnouncement.BridgeOnly(owner));
        return announcements;
    }

    private static void AddReplacedBridgeAnnouncements(List<DeviceExposureAnnouncement> announcements, CollapsePreRead pre,
        IReadOnlySet<Guid> retired, IReadOnlySet<Guid> movedFrom)
    {
        foreach (var id in pre.ReplacedExposed.Where(id => retired.Contains(id) || movedFrom.Contains(id) || pre.ReplacedLostActive.Contains(id)).Order())
            announcements.Add(DeviceExposureAnnouncement.BridgeOnly(id));
    }

    private static ExposureAnnotation CollapsedAwayAnnotation(DeviceModelCollapseResult collapsed, IReadOnlyList<Guid> lostAway,
        CapabilityAvailabilityDescriptor descriptor, DeviceExposureAnnouncement? structural)
    {
        var key = BridgeEndpointSet.FanOutKey(descriptor.DeviceType);
        var entries = lostAway.SelectMany(id => ExposureAnnotator.ForCollapsedAway(key,
            collapsed.Mapped.FirstOrDefault(plan => plan.OldDeviceId == id)?.Mappings ?? [])).Concat(structural?.Annotation.Entries ?? []).ToArray();
        return new(entries, true);
    }

    private async Task<string> DeviceNameAsync(Guid deviceId, CancellationToken cancellationToken) =>
        await db.LogicalDevices.AsNoTracking().Where(device => device.Id == deviceId).Select(device => device.FriendlyName)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? deviceId.ToString("D");

    public async Task<DeviceModelCollapseResult?> ApplyDeferredCollapseAsync(Guid sourceId, CollapseRequest collapse,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var handover = ConfigWrite.Adopt(transaction);
        var appends = new ModelChangeEntries();
        var rekey = new CollapseRekey(db, jobs, drafts, declarations, appends, time);
        var replaced = await rekey.ResolveAsync(collapse, cancellationToken).ConfigureAwait(false);
        foreach (var id in replaced.Select(item => item.Source.SourceId).Append(sourceId).Distinct().Order())
            await LockSourceAsync(id, cancellationToken).ConfigureAwait(false);
        var ownerId = await db.LogicalDevices.AsNoTracking()
            .Where(device => device.Sources.Any(item => item.Id == sourceId))
            .Select(device => (Guid?)device.Id).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (ownerId is not { } owner) return null;
        foreach (var id in replaced.Select(item => item.Source.DeviceId).Append(owner).Distinct().Order())
            await LockDeviceAsync(id, cancellationToken).ConfigureAwait(false);
        var rawJson = await db.DeviceCurrentStates.AsNoTracking().Where(state => state.DeviceSourceId == sourceId)
            .Select(state => state.CapabilityDescriptorJson).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (DeviceProjection.DeserializeAvailabilityDescriptor(rawJson) is not { } descriptor) return null;
        var pre = await PreReadCollapseAsync(owner, replaced, cancellationToken).ConfigureAwait(false);
        var collapsed = await rekey.ApplyAsync(collapse, owner, sourceId, descriptor, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var announcements = collapsed is null ? []
            : await CollapseAnnouncementsAsync(owner, collapsed, pre, descriptor, null, cancellationToken).ConfigureAwait(false);
        AppendBridgeEntries(appends, announcements);
        await appends.AppendAsync(transaction, changeLog, cancellationToken).ConfigureAwait(false);
        await handover.AppendAsync(changeLog, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (collapsed is not null) signal.Pulse();
        foreach (var announcement in announcements) await exposureAnnouncer.AnnounceAsync(announcement, CancellationToken.None).ConfigureAwait(false);
        return collapsed;
    }

    private IQueryable<LogicalDevice> ReturnTargets(Guid sourceId, DeviceType type)
    {
        var typeName = type.ToString().ToLower();
        return db.LogicalDevices.AsNoTracking()
            .Where(device => device.RetiredAtUtc != null && device.RehomedSourceId == sourceId && device.DeviceType.ToLower() == typeName)
            .OrderByDescending(device => device.RetiredAtUtc).ThenBy(device => device.Id);
    }

    internal static AdvisoryLockKey SourceKey(Guid sourceId) => AdvisoryLockKey.FromHashedText($"device-model-gate:{sourceId:D}");

    private async Task LockSourceAsync(Guid sourceId, CancellationToken cancellationToken) =>
        await db.Database.AdvisoryXactLockAsync(SourceKey(sourceId), cancellationToken: cancellationToken).ConfigureAwait(false);

    private async Task<DeviceModelGateResult> ApplyRehomeAsync(GateSnapshot snapshot, Guid sourceId, ModelChangeOrigin origin,
        Guid? redescribeJobId, CapabilityAvailabilityDescriptor descriptor, CapabilityAvailabilityDescriptor? stored,
        DescriptorDiffResult diff, DeviceRehomePlan plan, Guid? candidateId, CollapseRequest? collapse,
        ModelChangeEntries appends, IDbContextTransaction transaction, ConfigHandover handover, CancellationToken cancellationToken)
    {
        var oldDeviceId = snapshot.Device;
        var returnId = plan.Action == DeviceRehomeAction.ReturnTo ? candidateId : null;
        await LockRehomeDevicesAsync(oldDeviceId, returnId, cancellationToken).ConfigureAwait(false);

        var sourceOwner = await db.LogicalDevices.AsNoTracking().Where(device => device.Id == oldDeviceId)
            .SelectMany(device => device.Sources.Where(source => source.Id == sourceId).Select(source => source.Id))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (sourceOwner == Guid.Empty) throw new InvalidOperationException($"Device source {sourceId} changed owner while locked.");

        var oldExposed = await GateExposure.IsExposedAsync(db, oldDeviceId, cancellationToken).ConfigureAwait(false);
        var wasActive = oldExposed
            && await GateExposure.IsActiveSourceAsync(db, oldDeviceId, sourceId, snapshot.SourceCount, cancellationToken).ConfigureAwait(false);
        await RecordSourceRemovedEventAsync(oldDeviceId, sourceId, cancellationToken).ConfigureAwait(false);
        DiscardUnchangedAggregates(db);
        var old = await db.LogicalDevices.Include(device => device.Sources).ThenInclude(source => source.CurrentState)
            .SingleAsync(device => device.Id == oldDeviceId, cancellationToken).ConfigureAwait(false);
        if (old.Sources.Count != snapshot.SourceCount)
            throw new InvalidOperationException($"Device {oldDeviceId} changed its sources while the re-home was locking.");
        var target = await LoadReturnTargetAsync(returnId, cancellationToken).ConfigureAwait(false);
        var targetId = target?.Id ?? Guid.NewGuid();

        var now = RehomeTimestamp(old, target);
        var oldPreviousAvailability = old.Availability;
        DeviceAvailability? targetPreviousAvailability = target?.Availability;
        var result = LogicalDevice.RehomeSource(old, sourceId, descriptor.DeviceType.ToString(), target, targetId, now);
        if (old.IsRetired != plan.RetireOwner)
            throw new InvalidOperationException($"Device {oldDeviceId} was planned {(plan.RetireOwner ? "retired" : "kept")} but ended the other way.");
        if (result.TargetCreated)
            await AddTargetWithAccessRowsAsync(result.Target, oldDeviceId, now, cancellationToken).ConfigureAwait(false);
        await UpsertRehomedStateAsync(sourceId, descriptor, now, cancellationToken).ConfigureAwait(false);

        var oldJson = stored is null ? null : JsonSerializer.Serialize(stored, CapabilityDescriptorSerialization.Options);
        var newJson = JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);
        var deltaJson = JsonSerializer.Serialize(diff.Deltas, CapabilityDescriptorSerialization.Options);
        var eventId = Guid.NewGuid();
        var carried = oldExposed && RehomeCarryPlan.For(result.TargetCreated, old.IsRetired).CopyExposure;
        var annotation = ExposureAnnotator.Annotate(stored, descriptor, ParseDeviceType(snapshot.DeviceType), oldDeviceId, result.Target.Id,
            ModelChangePathKind.Structural, carried, wasActive);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, result.Target.Id, sourceId, OriginName(origin),
            diff.Classification.ToString(), oldJson, newJson, deltaJson, now, exposure: ExposureAnnotationJson.Serialize(annotation)));
        await jobs.EnqueueRevalidateInTransactionAsync(result.Target.Id, eventId, null, cancellationToken).ConfigureAwait(false);
        if (redescribeJobId is { } jobId)
            await jobs.TryCompleteRedescribeAsync(jobId, DeviceModelJobStates.Applied, null, eventId, cancellationToken).ConfigureAwait(false);
        var deferred = await CollapseWithRehome.QueueAsync(jobs, collapse, sourceId, result.Target.Id, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await RehomeCarry.ApplyAsync(db, RehomeCarryPlan.For(result.TargetCreated, old.IsRetired), oldDeviceId, result.Target.Id,
            result.Source.PluginInstanceId, now, appends, logger, cancellationToken).ConfigureAwait(false);
        await DeviceCapabilityRows.SyncAsync(db, result.Target.Id, sourceId, DeviceCapabilityRows.FromDescriptor(descriptor).ToList(),
            cancellationToken).ConfigureAwait(false);
        await appends.AppendAsync(transaction, changeLog, cancellationToken).ConfigureAwait(false);
        await handover.AppendAsync(changeLog, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        signal.Pulse();
        await rehomeAnnouncer.AnnounceAsync(new DeviceRehomeAnnouncement(oldDeviceId, old.FriendlyName, result.Target.Id,
            result.Target.FriendlyName, old.IsRetired, annotation.Entries.Count > 0 ? annotation : null), CancellationToken.None).ConfigureAwait(false);
        var changed = diff.Deltas.Where(delta => delta.Key is not null).Select(delta => delta.Key!).ToHashSet(StringComparer.Ordinal);
        return new DeviceModelGateResult(ModelChangePathKind.Structural, eventId, descriptor, changed)
        {
            Rehome = new DeviceModelRehomeResult(oldDeviceId, result.Target.Id, result.TargetCreated, old.IsRetired)
            {
                OldPreviousAvailability = oldPreviousAvailability,
                TargetPreviousAvailability = targetPreviousAvailability,
            },
            CollapseDeferred = deferred,
        };
    }

    private async Task LockRehomeDevicesAsync(Guid oldDeviceId, Guid? returnId, CancellationToken cancellationToken)
    {
        foreach (var id in new[] { oldDeviceId }.Concat(returnId is { } existingTarget ? [existingTarget] : []).Distinct().Order())
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR NO KEY UPDATE", cancellationToken).ConfigureAwait(false);
    }

    private async Task<LogicalDevice?> LoadReturnTargetAsync(Guid? returnId, CancellationToken cancellationToken) =>
        returnId is { } returnDeviceId
            ? await db.LogicalDevices.Include(device => device.Sources).ThenInclude(source => source.CurrentState)
                .SingleOrDefaultAsync(device => device.Id == returnDeviceId, cancellationToken).ConfigureAwait(false)
            : null;

    private DateTimeOffset RehomeTimestamp(LogicalDevice old, LogicalDevice? target)
    {
        var now = time.GetUtcNow();
        if (old.UpdatedAtUtc > now) now = old.UpdatedAtUtc;
        if (target is not null && target.UpdatedAtUtc > now) now = target.UpdatedAtUtc;
        return now;
    }

    private async Task AddTargetWithAccessRowsAsync(LogicalDevice target, Guid oldDeviceId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        db.LogicalDevices.Add(target);
        var overrides = await db.DeviceAccessOverrides.AsNoTracking().Where(row => row.LogicalDeviceId == oldDeviceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in overrides)
            db.DeviceAccessOverrides.Add(new DeviceAccessOverride(row.UserId, target.Id, row.Mode, now));
        var windows = await db.DeviceAccessTimeWindows.AsNoTracking().Where(row => row.LogicalDeviceId == oldDeviceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in windows)
            db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), row.UserId, target.Id,
                row.DayOfWeek, row.StartTime, row.EndTime));
    }

    private async Task UpsertRehomedStateAsync(Guid sourceId, CapabilityAvailabilityDescriptor descriptor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var state = await db.DeviceCurrentStates.SingleOrDefaultAsync(row => row.DeviceSourceId == sourceId, cancellationToken).ConfigureAwait(false);
        var document = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        if (state is null)
            db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, now, now, capabilityDescriptorJson: document));
        else
            state.UpdateCapabilityDescriptor(document, now);
    }

    internal static void DiscardUnchangedAggregates(ReeveDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries()
                     .Where(entry => entry.State == EntityState.Unchanged && entry.Entity is LogicalDevice or DeviceSource or DeviceCurrentState)
                     .ToList())
            entry.State = EntityState.Detached;
    }

    private static DeviceType ParseDeviceType(string value) => Enum.TryParse<DeviceType>(value, true, out var parsed)
        ? parsed : DeviceType.Unknown;

    internal static DescriptorDiffResult ComputeReportDiff(CapabilityAvailabilityDescriptor? stored,
        CapabilityAvailabilityDescriptor matched, DeviceType reportedType, DeviceType logicalType) =>
        DescriptorDiff.Compute(stored, matched with { DeviceType = reportedType }, logicalType);

    internal static (CapabilityAvailabilityDescriptor MatchedDescriptor, DescriptorDiffResult Diff,
        DeviceRehomePlan RehomePlan) ClassifyReport(CapabilityAvailabilityDescriptor? stored,
        CapabilityAvailabilityDescriptor incoming, DeviceType logicalType, int sourceCount, bool hasReturnTarget)
    {
        var matched = ChannelMatcher.Match(stored, incoming).Descriptor;
        var diff = ComputeReportDiff(stored, matched, incoming.DeviceType, logicalType);
        var plan = DeviceRehomePlanner.Plan(logicalType, incoming.DeviceType, sourceCount, hasReturnTarget);
        return (matched, diff, plan);
    }

    private sealed record GateSnapshot(Guid Device, string DeviceType, Guid Source, int SourceCount, JsonDocument? RawJson);

    internal static AdvisoryLockKey DeviceKey(Guid deviceId) => AdvisoryLockKey.FromHashedText($"device-model-gate-device:{deviceId:D}");

    private async Task LockDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
        await db.Database.AdvisoryXactLockAsync(DeviceKey(deviceId), cancellationToken: cancellationToken).ConfigureAwait(false);

    private static string OriginName(ModelChangeOrigin origin) => origin switch
    {
        ModelChangeOrigin.Discovery => "discovery",
        ModelChangeOrigin.CapabilitiesChanged => "capabilities-changed",
        ModelChangeOrigin.Rediscover => "redescribe",
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "This gate entry point only accepts plugin reports."),
    };
}
