using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class PluginRollTurnRefusedException(RefusalKind kind)
    : Exception($"the fence was refused inside a plugin roll turn: {Describe(kind)}")
{
    public RefusalKind Kind { get; } = kind;

    public static string Describe(RefusalKind kind) => kind switch
    {
        RefusalKind.Stopping => "the replica is stopping",
        RefusalKind.LeaseLost => "the turn's lease is lost",
        RefusalKind.BudgetSpent => "the turn is past its budget",
        _ => kind.ToString(),
    };
}
