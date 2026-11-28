using System.Collections.Frozen;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Infrastructure.Utility;

public sealed class DeltaUsageMeterIndex
{
    private UtilityMeterState? state;

    internal FrozenSet<(Guid LogicalDeviceId, string MetricName)> Series =>
        Volatile.Read(ref state)?.Series ?? FrozenSet<(Guid, string)>.Empty;

    internal void Install(UtilityMeterState value) => Volatile.Write(ref state, value);
}
