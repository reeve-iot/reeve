using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal enum MoveVerdict
{
    Open,
    Held,
}

internal static class PoolMoveGate
{
    public static MoveVerdict VerdictOf(string poolId, (string PoolId, InstanceState State)? observed, IReadOnlySet<string> lostPools) => observed switch
    {
        null => MoveVerdict.Open,
        { PoolId: var other } when other == poolId || lostPools.Contains(other) => MoveVerdict.Open,
        { State: InstanceState.Starting or InstanceState.Running or InstanceState.Stopping } => MoveVerdict.Held,
        { State: InstanceState.Failed failed } when failed.Fault.Code == InstanceFaults.StopFailed || InstanceFaults.IsUnknownOutcome(failed.Fault.Code) => MoveVerdict.Held,
        _ => MoveVerdict.Open,
    };

    public static IReadOnlySet<Guid> Held(string poolId, IEnumerable<Guid> wanted, Func<Guid, (string PoolId, InstanceState State)?> observedIn, IReadOnlySet<string> lostPools) =>
        wanted.Where(instanceId => VerdictOf(poolId, observedIn(instanceId), lostPools) == MoveVerdict.Held).ToHashSet();
}
