using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

internal sealed record ScanResult(IReadOnlyList<HoldChange> Changes);

internal sealed class TestScan(ReeveDbContext db, IBusinessEvents events, ILogger? logger = null)
{
    private readonly ILogger log = logger ?? NullLogger.Instance;

    public async Task<ScanResult> ReconcileDeviceAsync(Guid deviceId,
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
        Guid? modelEventId, DateTimeOffset now, HoldSettling settling, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await DeviceModelLock.TakeAsync(db, cancellationToken);
        var open = await db.DeviceModelFindings.Where(finding => finding.DeviceId == deviceId && finding.ClearedAtUtc == null)
            .ToListAsync(cancellationToken);
        var affected = open.Select(finding => new FindingObject(finding.ObjectType, finding.ObjectId)).ToHashSet();
        var inputs = await ScanInputReader.ReadAsync(db, [deviceId], open,
            await ModelEventReader.ReadAsync(db, deviceId, modelEventId, log, cancellationToken), cancellationToken);
        var evaluation = await evaluate(inputs[deviceId], cancellationToken);
        affected.UnionWith(evaluation.Findings.Select(item => new FindingObject(item.Reference.ObjectType, item.Reference.ObjectId)));
        if (FindingWriter.Apply(db, deviceId, open, evaluation, modelEventId, now))
            events.Raise(db, new FindingsChanged([deviceId]));
        await db.SaveChangesAsync(cancellationToken);
        var changes = await SettleHoldsAsync(db, events, affected, settling, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ScanResult(changes);
    }

    internal static async Task<IReadOnlyList<HoldChange>> SettleHoldsAsync(ReeveDbContext db, IBusinessEvents events,
        IReadOnlyCollection<FindingObject> affected, HoldSettling settling, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closures = await WorkflowClosureLookup.LoadAsync(db, cancellationToken);
        return await AutomationHoldSettlement.SettleAsync(db, events,
            await AutomationModelFindings.AutomationIdsOfAsync(db, affected, closures, cancellationToken), settling, now,
            cancellationToken, closures);
    }
}

internal sealed class TestRevalidation(ReeveDbContext db, IBusinessEvents events, IReadOnlyList<IDeviceReferenceSource> sources,
    ISystemClock clock)
{
    public async Task RevalidateDeviceAsync(Guid deviceId, RevalidationMode mode, Guid? modelEventId,
        IReadOnlySet<string>? changedKeys, CancellationToken cancellationToken)
    {
        ModelChangeCause cause = mode == RevalidationMode.Structural
            ? new ModelChangeCause.Structural(modelEventId ?? Guid.Empty)
            : new ModelChangeCause.Passthrough(changedKeys?.ToArray());
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var affected = await new ModelChangeFindings(db, events, NullLogger.Instance)
            .SettleAsync(sources, new DeviceModelChanged(deviceId, cause), clock.UtcNow, cancellationToken);
        await TestScan.SettleHoldsAsync(db, events, affected, HoldSettling.PlaceAndLift, clock.UtcNow, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
