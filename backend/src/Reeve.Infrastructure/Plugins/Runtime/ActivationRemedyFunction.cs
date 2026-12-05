namespace Reeve.Infrastructure.Plugins.Runtime;

public enum ActivationRemedy
{
    None,
    Restart,
    UpgradeHost,
    ReplaceArtifact,
}

public enum ActivationLane
{
    Native,
    Wasm,
}

public static class ActivationRemedyFunction
{
    public static (ActivationRemedy Remedy, string? Reason) Classify(
        ActivationOutcome outcome, ActivationLane lane, string? partsAfterRestart)
    {
        foreach (var call in outcome.Calls)
        {
            if (call.Result is CallResult.Failed failed
                && Reeve.Application.Versioning.PluginEntry.Refused.IsCuredByHostUpgrade(failed.Reason))
            {
                return (ActivationRemedy.UpgradeHost, failed.Reason);
            }
        }

        foreach (var call in outcome.Calls)
        {
            if (call.Kind == CallKind.Registration && call.Result is CallResult.Failed { RepeatsOnBoot: true } rejected)
            {
                return (ActivationRemedy.ReplaceArtifact, rejected.Reason);
            }
        }

        if (lane == ActivationLane.Wasm && FailedOnlyInTheVersionsOwnStarts(outcome))
        {
            return (ActivationRemedy.None, null);
        }

        if (outcome.Verdict == ActivationVerdict.Succeeded && partsAfterRestart is { Length: > 0 })
        {
            return (ActivationRemedy.Restart, $"Version {outcome.TargetVersion} is registered, but some of its parts load only after a restart. ({partsAfterRestart})");
        }

        if (outcome.Verdict == ActivationVerdict.Succeeded)
        {
            return (ActivationRemedy.None, null);
        }

        return (ActivationRemedy.Restart, outcome.Reason ?? "the activation did not run");
    }

    private static bool FailedOnlyInTheVersionsOwnStarts(ActivationOutcome outcome)
    {
        if (outcome.Verdict != ActivationVerdict.Failed || outcome.HostFailure is not null)
        {
            return false;
        }

        var ownFaults = 0;
        var withoutOwnFaults = new List<ActivationCall>(outcome.Calls.Count);
        foreach (var call in outcome.Calls)
        {
            if (call.Kind == CallKind.Start
                && call.Result is CallResult.Failed failed
                && string.Equals(failed.Version, outcome.TargetVersion, StringComparison.Ordinal))
            {
                ownFaults++;
                withoutOwnFaults.Add(call with { Result = new CallResult.Ok(outcome.TargetVersion) });
                continue;
            }

            withoutOwnFaults.Add(call);
        }

        return ownFaults > 0
            && ActivationVerdictFunction.Decide(outcome.TargetVersion, withoutOwnFaults, hostFailure: null, stopping: false).Verdict
                == ActivationVerdict.Succeeded;
    }
}
