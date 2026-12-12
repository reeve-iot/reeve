using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardBudget
{
    public static TimeSpan Answer(TimeSpan callDeadline, TimeSpan sendOverhead) => callDeadline + sendOverhead;

    public static TimeSpan Take(TimeSpan answer) => answer < PluginHolderCallBudget.TakeBound ? answer : PluginHolderCallBudget.TakeBound;
}
