using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public enum TurnOutcome
{
    Succeeded,
    Failed,
    Interrupted,
    DidNotRun,
}

public static class TurnOutcomeFunction
{
    public static (TurnOutcome Outcome, string Reason) Decide(
        ActivationOutcome activation, Func<TypeRuntimeState> readEndState, string target)
    {
        if (activation.DidNotRun is { } didNotRun)
        {
            return (TurnOutcome.DidNotRun, activation.Reason ?? $"did not run: {didNotRun}");
        }

        switch (activation.Verdict)
        {
            case ActivationVerdict.Failed or null:
                return (TurnOutcome.Failed, activation.Reason ?? "the activation failed");
            case ActivationVerdict.Interrupted:
                return (TurnOutcome.Interrupted, activation.Reason ?? "the replica is stopping");
        }

        TypeRuntimeState end;
        try
        {
            end = readEndState();
        }
        catch (Exception ex)
        {
            return (TurnOutcome.Failed, $"the end state could not be read: {ex.Message}");
        }

        var described = RollStates.Describe(end.State, end.Version, end.SafeMode)
            + (end.Blocks is { } blocks && string.Equals(blocks.Version, target, StringComparison.Ordinal) ? $"; {blocks.Describe()}" : "")
            + (end.AlertSubscribers is { } alertSubscribers && string.Equals(alertSubscribers.Version, target, StringComparison.Ordinal)
                ? $"; {alertSubscribers.Describe()}"
                : "");
        return RollStates.Of(end.State, end.Version, end.SafeMode, target).IsLaggard
            ? (TurnOutcome.Failed, $"activation succeeded but the replica reports {described}")
            : (TurnOutcome.Succeeded, $"activation succeeded; the replica reports {described}");
    }

    public static string Wire(TurnOutcome outcome) => outcome switch
    {
        TurnOutcome.Succeeded => "succeeded",
        TurnOutcome.Failed => "failed",
        TurnOutcome.Interrupted => "interrupted",
        TurnOutcome.DidNotRun => "did_not_run",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };
}
