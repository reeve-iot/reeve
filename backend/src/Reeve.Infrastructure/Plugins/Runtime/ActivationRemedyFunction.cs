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
        ActivationOutcome outcome, ActivationLane lane, bool bootOnlyPartsPending, BootOnlyPartKinds pendingBootOnlyParts = BootOnlyPartKinds.None)
    {
        foreach (var call in outcome.Calls)
        {
            if (call.Result is CallResult.Failed failed
                && Reeve.Application.Versioning.PluginEntry.Refused.IsCuredByHostUpgrade(failed.Reason))
            {
                return (ActivationRemedy.UpgradeHost, failed.Reason);
            }
            if (call.Result is CallResult.Failed failedFloor
                && PluginInstanceManager.PreflightDetailsOf(
                    failedFloor, Reeve.Application.Plugins.Validation.PreflightValidationFailure.Codes.MinBackendVersionFail)
                is { } floor)
            {
                return (ActivationRemedy.UpgradeHost, floor);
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

        if (outcome.Verdict == ActivationVerdict.Succeeded && bootOnlyPartsPending)
        {
            return (ActivationRemedy.Restart, BootOnlyPartsReason(outcome.TargetVersion, pendingBootOnlyParts));
        }

        if (outcome.Verdict == ActivationVerdict.Succeeded)
        {
            return (ActivationRemedy.None, null);
        }

        return (ActivationRemedy.Restart, outcome.Reason ?? "the activation did not run");
    }

    public static string BootOnlyPartsReason(string version, BootOnlyPartKinds kinds = BootOnlyPartKinds.None)
    {
        var names = new List<string>();
        if (kinds.HasFlag(BootOnlyPartKinds.WorkflowBlocks))
            names.Add("workflow blocks");
        if (kinds.HasFlag(BootOnlyPartKinds.Triggers))
            names.Add("triggers");
        if (kinds.HasFlag(BootOnlyPartKinds.AlertSubscribers))
            names.Add("alert subscribers");

        if (names.Count == 0)
            return $"Version {version} is registered, but the parts loaded at boot stay until the service restarts.";

        var list = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        return $"Version {version} is registered, but its {list} load only when the service restarts.";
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
