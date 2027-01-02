using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class ModelChangeFindings(ReeveDbContext db, IBusinessEvents events, ILogger logger)
{
    public async Task<IReadOnlyList<FindingObject>> SettleAsync(IReadOnlyList<IDeviceReferenceSource> sources,
        DeviceModelChanged happened, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var deviceId = happened.DeviceId;
        var types = sources.Select(source => source.ObjectType).Distinct().ToArray();
        var open = db.DeviceModelFindings.Where(finding => finding.DeviceId == deviceId && finding.ClearedAtUtc == null
            && types.Contains(finding.ObjectType));
        if (!await open.AnyAsync(cancellationToken) && (await ReadReferencesAsync(sources, deviceId, cancellationToken)).Count == 0)
            return [];
        await DeviceModelLock.TakeAsync(db, cancellationToken);
        var findings = await open.ToListAsync(cancellationToken);
        var affected = findings.Select(finding => new FindingObject(finding.ObjectType, finding.ObjectId)).ToHashSet();
        var modelEventId = happened.Cause is ModelChangeCause.Structural structural ? structural.ModelEventId : (Guid?)null;
        var inputs = await ScanInputReader.ReadAsync(db, [deviceId], findings,
            await ModelEventReader.ReadAsync(db, deviceId, modelEventId, logger, cancellationToken), cancellationToken);
        bool errorsChanged;
        if (inputs.TryGetValue(deviceId, out var input))
        {
            var evaluation = DeviceModelRevalidator.EvaluateChange(input,
                await ReadReferencesAsync(sources, deviceId, cancellationToken), happened.Cause);
            affected.UnionWith(evaluation.Findings.Select(item => new FindingObject(item.Reference.ObjectType, item.Reference.ObjectId)));
            errorsChanged = FindingWriter.Apply(db, deviceId, findings, evaluation, modelEventId, now);
        }
        else errorsChanged = FindingWriter.ClearAll(findings, now);

        if (errorsChanged) events.Raise(db, new FindingsChanged([deviceId]));
        await db.SaveChangesAsync(cancellationToken);
        return [.. affected];
    }

    private static async Task<IReadOnlyList<DeviceReference>> ReadReferencesAsync(IReadOnlyList<IDeviceReferenceSource> sources,
        Guid deviceId, CancellationToken cancellationToken)
    {
        var references = new List<DeviceReference>();
        foreach (var source in sources) references.AddRange(await source.ReadForDeviceAsync(deviceId, cancellationToken));
        return references;
    }
}
