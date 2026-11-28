namespace Reeve.Infrastructure.Plugins.Runtime;

public static class ActivationVerdictFunction
{
    public static (ActivationVerdict Verdict, string? Reason) Decide(
        string targetVersion, IReadOnlyList<ActivationCall> calls, string? hostFailure, bool stopping)
    {
        string? failure = stopping ? null : hostFailure;
        string? interruption = stopping && hostFailure is not null ? hostFailure : null;
        var registeredAtTarget = false;
        var registrationInterrupted = interruption is not null;

        foreach (var call in calls)
        {
            if (call.Kind == CallKind.Stop)
            {
                continue;
            }

            var result = stopping && call.Result is not CallResult.Ok ? new CallResult.Refused(RefusalKind.Stopping) : call.Result;
            switch (result)
            {
                case CallResult.Ok ok when string.Equals(ok.Version, targetVersion, StringComparison.Ordinal):
                    registeredAtTarget |= call.Kind == CallKind.Registration;
                    break;
                case CallResult.Ok ok:
                    failure ??= $"{Describe(call)} is at {ok.Version ?? "no version"}, not {targetVersion}";
                    break;
                case CallResult.Failed failed:
                    failure ??= $"{Describe(call)} failed: {failed.Reason}";
                    break;
                case CallResult.Cancelled:
                    failure ??= $"{Describe(call)} was cancelled";
                    break;
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                    interruption ??= $"{Describe(call)} was refused: the replica is stopping";
                    registrationInterrupted |= call.Kind == CallKind.Registration;
                    break;
                case CallResult.Refused refused:
                    failure ??= $"{Describe(call)} was refused: {refused.Kind}";
                    break;
            }
        }

        if (!registeredAtTarget && !registrationInterrupted)
        {
            failure ??= $"no registration at {targetVersion}";
        }

        if (failure is not null)
        {
            return (ActivationVerdict.Failed, failure);
        }

        return interruption is not null ? (ActivationVerdict.Interrupted, interruption) : (ActivationVerdict.Succeeded, null);
    }

    private static string Describe(ActivationCall call) => call.Subject switch
    {
        FaultSubject.Instance instance => $"{call.Kind} of instance {instance.InstanceId}",
        FaultSubject.Registration registration => $"{call.Kind} of {registration.PluginTypeId}",
        _ => call.Kind.ToString(),
    };
}
