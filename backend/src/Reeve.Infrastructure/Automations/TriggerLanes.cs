using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.Automations;

public enum TriggerLane
{
    Feed,
    Leader,
}

public enum TriggerLoop
{
    Leader,
    EveryReplica,
}

public static class TriggerLanes
{
    public static TriggerLane LaneOf(string triggerTypeId) =>
        TriggerSyncRunner.IsFeedDrivenTriggerType(triggerTypeId) ? TriggerLane.Feed : TriggerLane.Leader;

    public static TriggerLane LaneOf(TriggerSyncRow row) => LaneOf(row.TriggerTypeId);

    public static bool Arms(TriggerLoop loop, TriggerSyncRow row) => Arms(loop, LaneOf(row));

    public static bool Arms(TriggerLoop loop, TriggerLane lane) =>
        loop == TriggerLoop.Leader || lane == TriggerLane.Feed;

    public static bool Drains(TriggerLoop loop) => loop == TriggerLoop.Leader;

    public static bool Stops(TriggerLoop loop, TriggerLane lane) =>
        loop == TriggerLoop.Leader ? lane == TriggerLane.Leader : lane == TriggerLane.Feed;
}
