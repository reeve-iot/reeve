using System.Collections.Frozen;

namespace Reeve.Infrastructure.Utility.Reconciling;

public sealed class UtilityMeterState(FrozenSet<(Guid LogicalDeviceId, string MetricName)> series)
{
    internal FrozenSet<(Guid LogicalDeviceId, string MetricName)> Series { get; } = series;
}
