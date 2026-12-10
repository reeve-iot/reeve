namespace Reeve.Infrastructure.Plugins.Runtime;

public enum ActivationRemedy
{
    None,
    Restart,
    UpgradeHost,
    ReplaceArtifact,
}

public sealed record ActivationClassification(ActivationRemedy Remedy, string? Reason, ActivationCall? Refused = null);

public static class ActivationRemedyFunction
{
    public static ActivationClassification Classify(
        ActivationOutcome outcome, string? partsAfterRestart)
    {
        foreach (var call in outcome.Calls)
        {
            if (call.Result is CallResult.Failed { UpgradeHostCures: true } failed)
            {
                return new ActivationClassification(ActivationRemedy.UpgradeHost, failed.Reason);
            }
        }

        if (RefusedCall(outcome) is { Result: CallResult.Failed rejected } refused)
        {
            return new ActivationClassification(ActivationRemedy.ReplaceArtifact, rejected.Reason, refused);
        }

        if (FailedOnlyInTheVersionsOwnStarts(outcome))
        {
            return new ActivationClassification(ActivationRemedy.None, null);
        }

        if (outcome.Verdict == ActivationVerdict.Succeeded && partsAfterRestart is { Length: > 0 })
        {
            return new ActivationClassification(ActivationRemedy.Restart, $"Version {outcome.TargetVersion} is registered, but some of its parts load only after a restart. ({partsAfterRestart})");
        }

        if (outcome.Verdict == ActivationVerdict.Succeeded)
        {
            return new ActivationClassification(ActivationRemedy.None, null);
        }

        return new ActivationClassification(ActivationRemedy.Restart, outcome.Reason ?? "the activation did not run");
    }

    private static ActivationCall? RefusedCall(ActivationOutcome outcome)
    {
        foreach (var call in outcome.Calls)
        {
            if (call.Kind is CallKind.Registration or CallKind.Start or CallKind.Reload
                && call.Result is CallResult.Failed { RepeatsOnBoot: true })
            {
                return call;
            }
        }

        return null;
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
            if (call.Kind is CallKind.Start or CallKind.Reload
                && call.Result is CallResult.Failed failed
                && (string.Equals(failed.Version, outcome.TargetVersion, StringComparison.Ordinal)
                    || failed.AwayPoolId is not null
                    || failed.UnsettledPoolId is not null))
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
