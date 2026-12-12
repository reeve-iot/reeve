using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Application.Devices.ModelChanges;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class EfDeviceModelFindingStore(ReeveDbContext db, ILogger<EfDeviceModelFindingStore>? logger = null) : IDeviceModelFindingStore
{
    private const string WorkflowObjectType = "workflow";

    private const int AlertFindingSample = 50;
    private const int MaximumLabelLength = 256;

    public async Task<DeviceAlertSummary?> ReadDeviceAlertSummaryAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var device = await db.LogicalDevices.AsNoTracking().Where(item => item.Id == deviceId)
            .Select(item => new { item.FriendlyName, IsRetired = item.RetiredAtUtc != null, item.ReplacedByDeviceId })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (device is null) return null;
        var open = db.DeviceModelFindings.AsNoTracking().Where(finding => finding.DeviceId == deviceId
            && finding.ClearedAtUtc == null && finding.Severity == FindingSeverity.Error);
        var objectCount = await open.Select(finding => new { finding.ObjectType, finding.ObjectId }).Distinct()
            .CountAsync(cancellationToken).ConfigureAwait(false);
        var findings = objectCount == 0 ? [] : await open.OrderBy(finding => finding.ObjectType).ThenBy(finding => finding.ObjectId)
            .ThenBy(finding => finding.Reference).Take(AlertFindingSample)
            .Select(finding => new DeviceAlertFinding(finding.ObjectType, finding.ObjectId, finding.Code))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var replacement = device.IsRetired && device.ReplacedByDeviceId is { } replacementId
            ? await db.LogicalDevices.AsNoTracking().Where(item => item.Id == replacementId).Select(item => item.FriendlyName)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;
        return new DeviceAlertSummary(device.FriendlyName, device.IsRetired, replacement, objectCount, findings);
    }

    public async Task<IReadOnlyList<Guid>> ReadAlertReconciliationDeviceIdsAsync(CancellationToken cancellationToken)
    {
        var withErrors = await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null
            && finding.Severity == FindingSeverity.Error).Select(finding => finding.DeviceId).Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var parameters = await db.AlertRows.AsNoTracking().Where(row => row.Kind == "device.dependencies_broken" && row.Active)
            .Select(row => row.ParametersJson).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = new HashSet<Guid>(withErrors);
        foreach (var json in parameters)
        {
            var values = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (values is not null && values.TryGetValue("deviceId", out var raw) && Guid.TryParse(raw, out var id)) ids.Add(id);
        }
        return ids.Order().ToArray();
    }

    public async Task<IReadOnlyList<Guid>> ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken cancellationToken)
    {
        var parameters = await db.AlertRows.AsNoTracking().Where(row => row.Kind == "automation.disabled" && row.State == Reeve.Domain.Alerts.AlertState.Open)
            .Select(row => row.ParametersJson).ToListAsync(cancellationToken).ConfigureAwait(false);
        var alerted = new HashSet<Guid>();
        foreach (var json in parameters)
        {
            var values = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (values is not null && values.TryGetValue("automationId", out var raw) && Guid.TryParse(raw, out var id)) alerted.Add(id);
        }
        if (alerted.Count == 0) return [];
        var ids = alerted.ToArray();
        var stillDisabled = await db.Automations.AsNoTracking().Where(item => ids.Contains(item.Id) && item.DisabledReason != null)
            .Select(item => item.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return ids.Except(stillDisabled).Order().ToArray();
    }

    public async Task<DeviceModelReconcileResult> ReconcileDeviceAsync(Guid deviceId,
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
        Guid? modelEventId, DateTimeOffset now, CancellationToken cancellationToken, ModelScanKind scan = ModelScanKind.Other)
    {
        var tracked = db.ChangeTracker.Entries().ToDictionary(entry => entry.Entity,
            entry => (entry.State, Current: entry.CurrentValues.Clone(), Original: entry.OriginalValues.Clone(),
                Modified: entry.State == EntityState.Modified
                    ? entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToArray()
                    : []),
            ReferenceEqualityComparer.Instance);
        try
        {
            return await ReconcileDeviceCoreAsync(deviceId, evaluate, modelEventId, now, scan, cancellationToken);
        }
        catch
        {
            var cascadeTiming = db.ChangeTracker.CascadeDeleteTiming;
            db.ChangeTracker.CascadeDeleteTiming = Microsoft.EntityFrameworkCore.ChangeTracking.CascadeTiming.Never;
            try
            {
                RestoreTrackedEntries(tracked);
            }
            finally { db.ChangeTracker.CascadeDeleteTiming = cascadeTiming; }
            throw;
        }
    }

    private void RestoreTrackedEntries(
        Dictionary<object, (EntityState State, PropertyValues Current, PropertyValues Original, string[] Modified)> tracked)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToArray())
            if (!tracked.ContainsKey(entry.Entity)) entry.State = EntityState.Detached;
        foreach (var (entity, prior) in tracked)
            RestoreEntry(entity, prior);
    }

    private void RestoreEntry(object entity, (EntityState State, PropertyValues Current, PropertyValues Original, string[] Modified) prior)
    {
        var entry = db.Entry(entity);
        entry.State = EntityState.Unchanged;
        entry.CurrentValues.SetValues(prior.Current);
        entry.OriginalValues.SetValues(prior.Original);
        if (prior.State is EntityState.Added or EntityState.Deleted) entry.State = prior.State;
        else if (prior.State == EntityState.Unchanged) entry.State = EntityState.Unchanged;
        else
            foreach (var property in entry.Properties.Where(property => !property.Metadata.IsPrimaryKey()))
                if (property.IsModified != prior.Modified.Contains(property.Metadata.Name))
                    property.IsModified = !property.IsModified;
    }

    private async Task<DeviceModelReconcileResult> ReconcileDeviceCoreAsync(Guid deviceId,
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
        Guid? modelEventId, DateTimeOffset now, ModelScanKind scan, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await DeviceModelAdvisoryLocks.AcquireAsync(db, [deviceId], cancellationToken);

        var device = await db.LogicalDevices.AsNoTracking().Include(item => item.Sources).ThenInclude(source => source.CurrentState)
            .SingleOrDefaultAsync(item => item.Id == deviceId, cancellationToken);
        var active = await db.DeviceModelFindings.Where(finding => finding.DeviceId == deviceId && finding.ClearedAtUtc == null)
            .ToListAsync(cancellationToken);
        if (device is null)
            return await ClearFindingsOfRemovedDeviceAsync(active, now, transaction, cancellationToken);
        var scanInput = await BuildScanInputAsync(device, deviceId, active, modelEventId, cancellationToken);
        var evaluation = await evaluate(scanInput, cancellationToken);
        var desired = evaluation.Findings;
        await DeviceModelAdvisoryLocks.AcquireWorkflowAsync(db,
            active.Where(finding => finding.ObjectType == WorkflowObjectType).Select(finding => finding.ObjectId)
                .Concat(desired.Where(item => item.Reference.ObjectType == WorkflowObjectType)
                    .Select(item => item.Reference.ObjectId)), cancellationToken);
        var affected = active.Select(finding => (finding.ObjectType, finding.ObjectId))
            .Concat(desired.Select(item => (item.Reference.ObjectType, item.Reference.ObjectId))).Distinct().ToArray();
        var closures = await WorkflowClosureLookup.LoadAsync(db, cancellationToken);
        var blockingBefore = scan == ModelScanKind.JobTableRow ? await CountBlockingOnDeviceAsync(deviceId, affected, closures, cancellationToken) : null;
        ClearResolvedFindings(active, desired, evaluation, now);

        foreach (var item in desired)
            ApplyDesiredFinding(item, active, evaluation, deviceId, modelEventId, now);

        await db.SaveChangesAsync(cancellationToken);
        var outcome = await SynchronizeAutomationsWithOpenErrorsAsync(affected, now, scan, blockingBefore, closures, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DeviceModelReconcileResult(affected, outcome.Disabled, outcome.Resumed);
    }

    private async Task<DeviceModelReconcileResult> ClearFindingsOfRemovedDeviceAsync(List<DeviceModelFinding> active, DateTimeOffset now,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        await DeviceModelAdvisoryLocks.AcquireWorkflowAsync(db,
            active.Where(finding => finding.ObjectType == WorkflowObjectType).Select(finding => finding.ObjectId), cancellationToken);
        foreach (var finding in active) finding.Clear(now);
        await db.SaveChangesAsync(cancellationToken);
        var removed = await SynchronizeAutomationsWithOpenErrorsAsync(active.Select(finding => (finding.ObjectType, finding.ObjectId)).Distinct().ToArray(), now,
            ModelScanKind.Other, null, await WorkflowClosureLookup.LoadAsync(db, cancellationToken), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DeviceModelReconcileResult(active.Select(finding => (finding.ObjectType, finding.ObjectId)).Distinct().ToArray(), removed.Disabled, removed.Resumed);
    }

    private async Task<DeviceModelScanInput> BuildScanInputAsync(LogicalDevice device, Guid deviceId, List<DeviceModelFinding> active,
        Guid? modelEventId, CancellationToken cancellationToken)
    {
        var sources = device.Sources.Select(source => DeviceSourceModels.Of(source,
            CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(source.CurrentState?.CapabilityDescriptorJson))).ToArray();
        var deltas = modelEventId is null ? null : await ReadEventDeltasAsync(deviceId, modelEventId.Value, cancellationToken);
        IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered = modelEventId is null
            ? new Dictionary<ChannelRenumberKey, int?>()
            : ChannelRenumberMapReader.Read(deltas, modelEventId.Value, logger);
        var buttonListDropped = modelEventId is { } eventId && ChannelRenumberMapReader.ButtonListDropped(deltas, eventId, logger);
        var openChannelMissing = active.Where(finding => finding.Code is "device.channel.missing" or "device.channel.renumbered")
            .Select(finding => new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference)).ToHashSet();
        DeviceRetirement? retirement = null;
        if (device.IsRetired)
        {
            var replacementExists = device.ReplacedByDeviceId is { } replacementId
                && await db.LogicalDevices.AsNoTracking().AnyAsync(item => item.Id == replacementId, cancellationToken);
            retirement = new DeviceRetirement(replacementExists);
        }
        var openLabels = new Dictionary<DeviceModelReferenceKey, string>();
        foreach (var finding in active.Where(finding => !string.IsNullOrWhiteSpace(finding.ChannelLabel)))
            openLabels.TryAdd(new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference), finding.ChannelLabel!);
        var operatorLabels = new Dictionary<ChannelRenumberKey, string>();
        foreach (var label in await db.DeviceChannelLabels.AsNoTracking().Where(item => item.LogicalDeviceId == deviceId).ToListAsync(cancellationToken))
            operatorLabels.TryAdd(new ChannelRenumberKey(label.CapabilityKey, label.ChannelIndex), label.FriendlyName);
        return new DeviceModelScanInput(sources, renumbered, retirement, buttonListDropped, openChannelMissing,
            device.FriendlyName, ChannelRenumberMapReader.ReadLabels(deltas), openLabels, operatorLabels);
    }

    private static void ClearResolvedFindings(List<DeviceModelFinding> active, IReadOnlyList<DeviceModelFindingProposal> desired,
        DeviceModelFindingEvaluation evaluation, DateTimeOffset now)
    {
        var desiredKeys = desired.Select(item => (item.Reference.ObjectType, item.Reference.ObjectId, item.Reference.Reference)).ToHashSet();
        var evaluatedKeys = EvaluatedKeys(active, evaluation);
        foreach (var finding in active)
        {
            var key = new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference);
            if ((evaluation.Scope == ScanScope.Complete || evaluatedKeys.Contains(key))
                && !desiredKeys.Contains((finding.ObjectType, finding.ObjectId, finding.Reference))) finding.Clear(now);
        }
    }

    private static IReadOnlySet<DeviceModelReferenceKey> EvaluatedKeys(List<DeviceModelFinding> active, DeviceModelFindingEvaluation evaluation) =>
        evaluation.Scope switch
        {
            ScanScope.Complete => active.Select(finding => new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference)).ToHashSet(),
            ScanScope.References => evaluation.EvaluatedReferences,
            _ => evaluation.EvaluatedReferences.Concat(active.Where(finding => evaluation.ObjectType is null
                    || (finding.ObjectType == evaluation.ObjectType && finding.ObjectId == evaluation.ObjectId))
                .Select(finding => new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference))).ToHashSet(),
        };

    private void ApplyDesiredFinding(DeviceModelFindingProposal item, List<DeviceModelFinding> active, DeviceModelFindingEvaluation evaluation,
        Guid deviceId, Guid? modelEventId, DateTimeOffset now)
    {
        var existing = active.FirstOrDefault(finding => finding.ObjectType == item.Reference.ObjectType
            && finding.ObjectId == item.Reference.ObjectId && finding.Reference == item.Reference.Reference);
        var keepRenumbered = existing?.Code == "device.channel.renumbered"
            && item.Code is "device.channel.missing" or "device.channel.renumbered";
        var code = keepRenumbered ? existing!.Code : item.Code;
        var message = keepRenumbered ? existing!.Message : item.Message;
        var proposed = keepRenumbered ? existing!.ChannelLabel ?? item.ChannelLabel : item.ChannelLabel;
        var channelLabel = proposed is { Length: > MaximumLabelLength } overlong ? overlong[..MaximumLabelLength] : proposed;
        var severity = item.Severity;
        if (existing is { Severity: FindingSeverity.Error } && item.Severity == FindingSeverity.Warning && existing.Code != item.Code) return;
        if (existing is not null && existing.Code == code)
        {
            ReraiseExisting(existing, evaluation, severity, message, keepRenumbered ? null : modelEventId, channelLabel);
            return;
        }
        if (existing is not null) existing.Clear(now);
        db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), deviceId, item.Reference.ObjectType,
            item.Reference.ObjectId, item.Reference.Reference, code, message, severity, modelEventId, now, channelLabel));
    }

    private static void ReraiseExisting(DeviceModelFinding existing, DeviceModelFindingEvaluation evaluation, FindingSeverity severity,
        string message, Guid? eventId, string? channelLabel)
    {
        var keep = evaluation.KeepExistingSeverity || existing.Severity == FindingSeverity.Error;
        existing.Reraise(keep ? existing.Severity : severity, message, eventId, channelLabel);
    }

    private async Task<string?> ReadEventDeltasAsync(Guid deviceId, Guid modelEventId, CancellationToken cancellationToken) =>
        await db.DeviceModelEvents.AsNoTracking().Where(item => item.Id == modelEventId && item.DeviceId == deviceId)
            .Select(item => item.Deltas).SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> ReadDeviceIdsForObjectAsync(string objectType, Guid objectId, CancellationToken cancellationToken) =>
        await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ObjectType == objectType
            && finding.ObjectId == objectId && finding.ClearedAtUtc == null).Select(finding => finding.DeviceId)
            .Distinct().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DisabledAutomation>> ReapplyBlockingAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await AutomationModelBlock.ApplyForWorkflowsAsync(db, [workflowId], now, cancellationToken);

    private async Task<List<Guid>> AutomationIdsOfAsync(IReadOnlyCollection<(string ObjectType, Guid ObjectId)> affected,
        WorkflowClosureLookup closures, CancellationToken cancellationToken)
    {
        var automationIds = affected.Where(item => item.ObjectType == "automation").Select(item => item.ObjectId).ToArray();
        var workflowIds = affected.Where(item => item.ObjectType == WorkflowObjectType).Select(item => item.ObjectId).ToArray();
        var viaWorkflows = await AutomationModelBlock.AutomationIdsOfWorkflowsAsync(db, workflowIds, closures, cancellationToken);
        var direct = await db.Automations.AsNoTracking().Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => automation.Id).ToListAsync(cancellationToken);
        return viaWorkflows.Union(direct).ToList();
    }

    private async Task<IReadOnlyDictionary<Guid, int>> CountBlockingOnDeviceAsync(Guid deviceId, IReadOnlyCollection<(string ObjectType, Guid ObjectId)> affected,
        WorkflowClosureLookup closures, CancellationToken cancellationToken) =>
        await AutomationModelBlock.CountOnDeviceAsync(db, deviceId, await AutomationIdsOfAsync(affected, closures, cancellationToken), closures, cancellationToken);

    private async Task<ModelBlockOutcome> SynchronizeAutomationsWithOpenErrorsAsync(IReadOnlyCollection<(string ObjectType, Guid ObjectId)> affected,
        DateTimeOffset now, ModelScanKind scan, IReadOnlyDictionary<Guid, int>? blockingBefore, WorkflowClosureLookup closures, CancellationToken cancellationToken) =>
        await AutomationModelBlock.ApplyScanAsync(db, await AutomationIdsOfAsync(affected, closures, cancellationToken), now, scan, blockingBefore, closures, cancellationToken);
}
