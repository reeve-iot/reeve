using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardBudget
{
    public static readonly TimeSpan WithoutDeadline = TimeSpan.FromMinutes(10);

    public static bool IsInfinite(TimeSpan callDeadline) => callDeadline == Timeout.InfiniteTimeSpan;

    public static long? Carried(TimeSpan callDeadline) =>
        IsInfinite(callDeadline) ? null : (long)Math.Ceiling(callDeadline.TotalMilliseconds);

    public static TimeSpan Answer(TimeSpan callDeadline, TimeSpan sendOverhead) =>
        (IsInfinite(callDeadline) ? WithoutDeadline : callDeadline) + sendOverhead;

    public static TimeSpan Take(TimeSpan answer) => answer < PluginHolderCallBudget.TakeBound ? answer : PluginHolderCallBudget.TakeBound;
}
