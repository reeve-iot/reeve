using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Reconciling;

public sealed record UtilityMeterRow(Guid Id, Guid DeviceId, string Property, string Unit, MeasurementKind Kind);

internal static class UtilityMeterStateLoader
{
    internal static Task<List<UtilityMeterRow>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.UtilityMeters.AsNoTracking()
            .OrderBy(meter => meter.Id)
            .Select(meter => new UtilityMeterRow(meter.Id, meter.SourceDeviceId, meter.SourceProperty, meter.Unit, meter.MeasurementKind))
            .ToListAsync(cancellationToken);
}
