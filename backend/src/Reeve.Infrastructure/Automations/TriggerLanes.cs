using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Automations;

public enum TriggerLane
{
    Feed,
    Host,
    Leader,
}

public enum TriggerLoop
{
    Leader,
    EveryReplica,
}

public readonly record struct TriggerPlacement(TriggerLane Lane, string? PoolId);

public sealed class TriggerLanes(
    IOwnershipCoordinationMode coordination,
    IPoolHostRule rule,
    IPoolAssignments assignments,
    Func<string, string?> declaredTriggerOwnerOf)
{
    public bool IsClustered => coordination.IsClustered;

    public TriggerPlacement PlacementOf(string triggerTypeId)
    {
        if (TriggerSyncRunner.IsFeedDrivenTriggerType(triggerTypeId))
        {
            return new TriggerPlacement(TriggerLane.Feed, null);
        }

        if (declaredTriggerOwnerOf(triggerTypeId) is { } owner && assignments.PoolOf(owner) is var poolId && rule.SingleCopy(poolId))
        {
            return new TriggerPlacement(TriggerLane.Host, poolId);
        }

        return new TriggerPlacement(TriggerLane.Leader, null);
    }

    public TriggerLane LaneOf(string triggerTypeId) => PlacementOf(triggerTypeId).Lane;

    public TriggerLane LaneOf(TriggerSyncRow row) => LaneOf(row.TriggerTypeId);

    public bool HostsPool(string poolId) => rule.SingleCopy(poolId) && !rule.Holds(poolId);

    public bool Arms(TriggerLoop loop, TriggerSyncRow row)
    {
        var placement = PlacementOf(row.TriggerTypeId);
        return Arms(loop, placement.Lane) && (placement.PoolId is null || HostsPool(placement.PoolId));
    }

    public static bool Arms(TriggerLoop loop, TriggerLane lane) =>
        loop == TriggerLoop.Leader ? lane != TriggerLane.Host : lane != TriggerLane.Leader;

    public static bool Drains(TriggerLoop loop, TriggerLane lane) =>
        loop == TriggerLoop.Leader ? lane != TriggerLane.Host : lane == TriggerLane.Host;

    public static bool Stops(TriggerLoop loop, TriggerLane lane) =>
        loop == TriggerLoop.Leader ? lane == TriggerLane.Leader : lane != TriggerLane.Leader;
}
