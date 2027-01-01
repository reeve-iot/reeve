using System.Collections.Frozen;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Reconciling;

public sealed class UtilityMeterState(FrozenSet<(Guid LogicalDeviceId, string MetricName)> series)
{
    internal FrozenSet<(Guid LogicalDeviceId, string MetricName)> Series { get; } = series;

    internal static UtilityMeterState Of(IEnumerable<UtilityMeterRow> meters) =>
        new(meters
            .Where(meter => meter.Kind == MeasurementKind.DeltaUsage)
            .Select(meter => (meter.DeviceId, meter.Property))
            .ToFrozenSet());
}
