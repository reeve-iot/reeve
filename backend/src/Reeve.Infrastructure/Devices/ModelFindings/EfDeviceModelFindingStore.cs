using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using Reeve.Application.Devices.ModelChanges;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class EfDeviceModelFindingStore(ReeveDbContext db, IBusinessEvents events, ILogger<EfDeviceModelFindingStore>? logger = null)
    : IDeviceModelFindingStore
{
    private const string WorkflowObjectType = "workflow";

    public async Task<DeviceModelReconcileResult> ReconcileDeviceAsync(Guid deviceId,
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
        Guid? modelEventId, DateTimeOffset now, HoldSettling settling, CancellationToken cancellationToken)
    {
        var tracked = db.ChangeTracker.Entries().ToDictionary(entry => entry.Entity,
            entry => (entry.State, Current: entry.CurrentValues.Clone(), Original: entry.OriginalValues.Clone(),
                Modified: entry.State == EntityState.Modified
                    ? entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToArray()
                    : []),
            ReferenceEqualityComparer.Instance);
        try
        {
            return await ReconcileDeviceCoreAsync(deviceId, evaluate, modelEventId, now, settling, cancellationToken);
        }
        catch
        {
            var cascadeTiming = db.ChangeTracker.CascadeDeleteTiming;
            db.ChangeTracker.CascadeDeleteTiming = CascadeTiming.Never;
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
        Guid? modelEventId, DateTimeOffset now, HoldSettling settling, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await DeviceModelLock.TakeAsync(db, cancellationToken);

        var active = await db.DeviceModelFindings.Where(finding => finding.DeviceId == deviceId && finding.ClearedAtUtc == null)
            .ToListAsync(cancellationToken);
        var inputs = await ScanInputReader.ReadAsync(db, [deviceId], active,
            await ReadModelEventAsync(deviceId, modelEventId, cancellationToken), cancellationToken);
        var affected = active.Select(finding => (finding.ObjectType, finding.ObjectId)).ToList();
        bool errorsChanged;
        if (inputs.TryGetValue(deviceId, out var input))
        {
            var evaluation = await evaluate(input, cancellationToken);
            affected.AddRange(evaluation.Findings.Select(item => (item.Reference.ObjectType, item.Reference.ObjectId)));
            errorsChanged = FindingWriter.Apply(db, deviceId, active, evaluation, modelEventId, now);
        }
        else errorsChanged = FindingWriter.ClearAll(active, now);

        if (errorsChanged) events.Raise(db, new FindingsChanged([deviceId]));
        await db.SaveChangesAsync(cancellationToken);
        var changes = await SettleAffectedAsync(affected.Distinct().ToArray(), settling, now,
            await WorkflowClosureLookup.LoadAsync(db, cancellationToken), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DeviceModelReconcileResult(changes);
    }

    private async Task<ModelEventFacts> ReadModelEventAsync(Guid deviceId, Guid? modelEventId, CancellationToken cancellationToken)
    {
        if (modelEventId is not { } eventId) return ModelEventFacts.None;
        var deltas = await db.DeviceModelEvents.AsNoTracking().Where(item => item.Id == eventId && item.DeviceId == deviceId)
            .Select(item => item.Deltas).SingleOrDefaultAsync(cancellationToken);
        return new ModelEventFacts(ChannelRenumberMapReader.Read(deltas, eventId, logger),
            ChannelRenumberMapReader.ButtonListDropped(deltas, eventId, logger), ChannelRenumberMapReader.ReadLabels(deltas));
    }

    public async Task<IReadOnlyList<HoldChange>> SettleObjectsAsync(IReadOnlyCollection<FindingObject> objects,
        Func<CancellationToken, Task<IReadOnlyList<DeviceReference>>> read, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await DeviceModelLock.TakeAsync(db, cancellationToken);
        var affected = await new ObjectFindings(db, events).SettleAsync(objects, await read(cancellationToken), now, cancellationToken);
        var changes = affected.Count == 0
            ? []
            : await SettleAffectedAsync(affected.Select(item => (item.ObjectType, item.ObjectId)).ToArray(), HoldSettling.PlaceOnly, now,
                await WorkflowClosureLookup.LoadAsync(db, cancellationToken), cancellationToken);
        if (own is not null) await own.CommitAsync(cancellationToken);
        return changes;
    }

    public async Task<IReadOnlyList<HoldChange>> ReapplyBlockingAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await AutomationHoldSettlement.SettleLockedAsync(db, events,
            await AutomationModelBlock.AutomationIdsOfWorkflowsAsync(db, [workflowId], null, cancellationToken),
            HoldSettling.PlaceAndLift, now, cancellationToken);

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

    private async Task<IReadOnlyList<HoldChange>> SettleAffectedAsync(IReadOnlyCollection<(string ObjectType, Guid ObjectId)> affected,
        HoldSettling settling, DateTimeOffset now, WorkflowClosureLookup closures, CancellationToken cancellationToken) =>
        await AutomationHoldSettlement.SettleAsync(db, events, await AutomationIdsOfAsync(affected, closures, cancellationToken), settling,
            now, cancellationToken, closures);
}
