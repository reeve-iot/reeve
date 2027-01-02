using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class ObjectFindings(ReeveDbContext db, IBusinessEvents events) : IObjectFindings
{
    public Task LockAsync(CancellationToken cancellationToken) => DeviceModelLock.TakeAsync(db, cancellationToken);

    public async Task<IReadOnlyList<FindingObject>> SettleAsync(IReadOnlyCollection<FindingObject> objects,
        IReadOnlyCollection<DeviceReference> references, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Findings of objects are settled within the transaction of the write.");
        if (objects.Count == 0) return [];
        var open = await OpenOfAsync(objects, cancellationToken);
        var referenced = references.ToLookup(reference => reference.DeviceId);
        var openByDevice = open.ToLookup(finding => finding.DeviceId);
        var deviceIds = references.Select(reference => reference.DeviceId).Concat(open.Select(finding => finding.DeviceId))
            .Distinct().Order().ToArray();
        if (deviceIds.Length == 0) return [];
        var inputs = await ScanInputReader.ReadAsync(db, deviceIds, open, ModelEventFacts.None, cancellationToken);
        var affected = open.Select(finding => new FindingObject(finding.ObjectType, finding.ObjectId)).ToHashSet();
        var changed = new List<Guid>();
        foreach (var deviceId in deviceIds)
        {
            var current = openByDevice[deviceId].ToArray();
            if (!inputs.TryGetValue(deviceId, out var input))
            {
                if (FindingWriter.ClearAll(current, now)) changed.Add(deviceId);
                continue;
            }

            var evaluation = DeviceModelRevalidator.EvaluateReferences(input, referenced[deviceId].ToArray(),
                RevalidationMode.Structural, ScanScope.ReferencesAndOpenFindings) with { KeepExistingSeverity = true };
            affected.UnionWith(evaluation.Findings.Select(item => new FindingObject(item.Reference.ObjectType, item.Reference.ObjectId)));
            if (FindingWriter.Apply(db, deviceId, current, evaluation, null, now)) changed.Add(deviceId);
        }

        if (changed.Count > 0) events.Raise(db, new FindingsChanged(changed));
        await db.SaveChangesAsync(cancellationToken);
        return affected.ToArray();
    }

    private async Task<IReadOnlyList<DeviceModelFinding>> OpenOfAsync(IReadOnlyCollection<FindingObject> objects,
        CancellationToken cancellationToken)
    {
        var ids = objects.Select(item => item.ObjectId).Distinct().ToArray();
        var wanted = objects.ToHashSet();
        var open = await db.DeviceModelFindings.Where(finding => finding.ClearedAtUtc == null && ids.Contains(finding.ObjectId))
            .ToListAsync(cancellationToken);
        return open.Where(finding => wanted.Contains(new FindingObject(finding.ObjectType, finding.ObjectId))).ToArray();
    }
}
