using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardBudget
{
    public static readonly TimeSpan Reload = TimeSpan.FromSeconds(90);

    public static readonly TimeSpan Assign = TimeSpan.FromSeconds(90);

    public static long Carried(TimeSpan callDeadline) => (long)Math.Ceiling(callDeadline.TotalMilliseconds);

    public static TimeSpan Answer(TimeSpan callDeadline, TimeSpan sendOverhead) => callDeadline + sendOverhead;

    public static TimeSpan Take(TimeSpan answer) => answer < PluginHolderCallBudget.TakeBound ? answer : PluginHolderCallBudget.TakeBound;

    public static OwnerBudget Of(TimeSpan callDeadline, TimeSpan sendOverhead)
    {
        var answer = Answer(callDeadline, sendOverhead);
        return new OwnerBudget(answer, Take(answer), PoolHostKey.OwnerWait);
    }
}
