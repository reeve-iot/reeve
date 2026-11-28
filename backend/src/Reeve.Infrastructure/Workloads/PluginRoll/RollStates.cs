using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public readonly record struct RollStateMeaning(bool IsLaggard, bool TurnSkips, bool HoldsDone);

public static class RollStates
{
    private static readonly RollStateMeaning AtTarget = new(IsLaggard: false, TurnSkips: true, HoldsDone: false);
    private static readonly RollStateMeaning Laggard = new(IsLaggard: true, TurnSkips: false, HoldsDone: true);

    public static RollStateMeaning NoReport => Laggard;

    public static RollStateMeaning Of(ReplicaTypeState state, string? version, SafeModeCause safeMode, string target)
    {
        if (safeMode != SafeModeCause.Off)
        {
            return AtTarget;
        }

        return state is ReplicaTypeState.LoadedAt or ReplicaTypeState.LoadedAtNeedsRestart
                   or ReplicaTypeState.RegisteredAtNothingRunning
               && string.Equals(version, target, StringComparison.Ordinal)
            ? AtTarget
            : Laggard;
    }

    public static string Describe(ReplicaTypeState state, string? version, SafeModeCause safeMode)
    {
        var at = version ?? "no version";
        return safeMode switch
        {
            SafeModeCause.Manual => "in safe mode (manual)",
            SafeModeCause.AutoAfterBootFailures => "in safe mode after boot failures",
            _ => state switch
            {
                ReplicaTypeState.Booting => "booting",
                ReplicaTypeState.Starting => "starting",
                ReplicaTypeState.LoadedAt => $"loaded at {at}",
                ReplicaTypeState.LoadedAtNeedsRestart => $"loaded at {at}, needs a restart",
                ReplicaTypeState.RegisteredAtNothingRunning => $"registered at {at}, nothing running",
                ReplicaTypeState.Mixed => "mixed",
                ReplicaTypeState.NotRegistered => "not registered",
                _ => state.ToString(),
            },
        };
    }
}
