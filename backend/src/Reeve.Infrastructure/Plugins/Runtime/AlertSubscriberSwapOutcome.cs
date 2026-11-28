namespace Reeve.Infrastructure.Plugins.Runtime;

public sealed record AlertSubscriberSwapOutcome(string? Version, PartSwapResult Result, string? Reason)
{
    public bool Swapped => Result == PartSwapResult.Swapped;

    public static AlertSubscriberSwapOutcome Live(string? version) => new(version, PartSwapResult.Swapped, null);

    public static AlertSubscriberSwapOutcome AfterRestart(string? version, string reason) =>
        new(version, PartSwapResult.AfterRestart, reason);

    public static AlertSubscriberSwapOutcome NotSwapped(string? version, string reason) =>
        new(version, PartSwapResult.NotSwapped, reason);

    public string Describe() => Result switch
    {
        PartSwapResult.Swapped => "alert subscribers swapped live",
        PartSwapResult.AfterRestart => $"alert subscribers after restart: {Reason}",
        _ => $"alert subscribers not swapped: {Reason}",
    };
}

internal static class ActivationShortfall
{
    public static string? Of(IReadOnlyList<ActivationCall> calls, string? hostFailure, string? version) =>
        hostFailure ?? calls.Select(call => ShortfallOf(call, version)).FirstOrDefault(shortfall => shortfall is not null);

    private static string? ShortfallOf(ActivationCall call, string? version)
    {
        var what = $"the {call.Kind.ToString().ToLowerInvariant()} of {Describe(call.Subject)}";
        return call.Result switch
        {
            CallResult.Ok ok when string.Equals(ok.Version, version, StringComparison.Ordinal) => null,
            CallResult.Ok ok => $"{what} left it at {ok.Version ?? "no version"}, not {version}",
            CallResult.SkippedSafeMode or CallResult.NotStarted or CallResult.Gone or CallResult.NotApplicable => null,
            _ => $"{what} did not succeed",
        };
    }

    private static string Describe(FaultSubject subject) => subject switch
    {
        FaultSubject.Instance instance => $"instance {instance.InstanceId}",
        FaultSubject.Registration registration => registration.PluginTypeId,
        _ => subject.ToString(),
    };
}
