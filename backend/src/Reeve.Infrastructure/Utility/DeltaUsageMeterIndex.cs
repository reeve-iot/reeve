using System.Collections.Frozen;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Infrastructure.Utility;

public sealed class DeltaUsageMeterIndex(IConfigView<UtilityMeterState> meters)
{
    internal FrozenSet<(Guid LogicalDeviceId, string MetricName)> Series =>
        meters.TryGet()?.Series ?? FrozenSet<(Guid, string)>.Empty;
}
