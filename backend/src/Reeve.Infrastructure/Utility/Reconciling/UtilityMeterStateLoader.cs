using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Reconciling;

internal static class UtilityMeterStateLoader
{
    internal static Task<List<(Guid LogicalDeviceId, string MetricName)>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.UtilityMeters.AsNoTracking()
            .Where(meter => meter.MeasurementKind == MeasurementKind.DeltaUsage)
            .OrderBy(meter => meter.SourceDeviceId).ThenBy(meter => meter.SourceProperty)
            .Select(meter => new ValueTuple<Guid, string>(meter.SourceDeviceId, meter.SourceProperty))
            .ToListAsync(cancellationToken);
}
