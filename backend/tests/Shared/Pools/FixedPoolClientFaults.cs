using Reeve.Application.ReplicaStatus;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolClientFaults(params PoolClientFaultStatus[] faults) : IPoolClientFaultSource
{
    public IReadOnlyList<PoolClientFaultStatus> Current() => faults;
}
