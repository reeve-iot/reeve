namespace Reeve.Infrastructure.Plugins.Runtime;

public enum InstanceStatus
{
    Starting,
    Running,
    Faulted,
    Stopped,
}

public sealed record InstanceRecord(Guid InstanceId, string PluginTypeId, string? Version, InstanceStatus Status);

public abstract record FaultSubject
{
    private FaultSubject()
    {
    }

    public sealed record Instance(Guid InstanceId) : FaultSubject;

    public sealed record Registration(string PluginTypeId) : FaultSubject
    {
        public bool Equals(Registration? other) =>
            other is not null && string.Equals(PluginTypeId, other.PluginTypeId, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(PluginTypeId);
    }
}

public sealed record OccurrenceKey(string ReplicaId, Guid Incarnation, FaultSubject Subject, string? Version);

public sealed record FaultOccurrences(
    OccurrenceKey Key,
    string PluginTypeId,
    long FirstSequence,
    long LatestSequence,
    int Count,
    string LatestReason,
    DateTimeOffset LatestAtUtc);

public enum RefusalKind
{
    Stopping,
    LeaseLost,
    BudgetSpent,
}

public enum NotStartedReason
{
    RowDisabled,
    RowGone,
    NotPoolHost,
}

public abstract record CallResult
{
    private CallResult()
    {
    }

    public sealed record Ok(string? Version) : CallResult;

    public sealed record Failed(string Reason, string? Version) : CallResult
    {
        public bool RepeatsOnBoot { get; init; }

        public bool UpgradeHostCures { get; init; }

        public bool IsRefusal { get; init; }

        public string? AwayPoolId { get; init; }

        public string? UnsettledPoolId { get; init; }

        public static Failed Refusal(string reason, string? version, bool repeatsOnBoot, bool upgradeHostCures = false) =>
            new(reason, repeatsOnBoot ? version : null) { RepeatsOnBoot = repeatsOnBoot, UpgradeHostCures = upgradeHostCures, IsRefusal = true };
    }

    public sealed record Refused(RefusalKind Kind) : CallResult;

    public sealed record Cancelled : CallResult;

    public sealed record Gone : CallResult;

    public sealed record NotApplicable : CallResult;

    public sealed record NotStarted(NotStartedReason Reason) : CallResult;

    public sealed record SkippedSafeMode : CallResult;

    public sealed record Stopped : CallResult;

    public sealed record FailedToStop(string Reason, string? Version) : CallResult;
}

public enum CallKind
{
    Registration,
    Start,
    Reload,
    Stop,
}

public sealed record ActivationCall(CallKind Kind, FaultSubject Subject, CallResult Result);

public enum ActivationVerdict
{
    Succeeded,
    Interrupted,
    Failed,
}

public enum DidNotRunReason
{
    Busy,
    Declined,
    NotReady,
}

public sealed record ActivationOutcome(
    string TargetVersion,
    ActivationVerdict? Verdict,
    DidNotRunReason? DidNotRun,
    IReadOnlyList<ActivationCall> Calls,
    string? Reason)
{
    public string? HostFailure { get; init; }

    public static ActivationOutcome NotRun(string targetVersion, DidNotRunReason reason, string detail) =>
        new(targetVersion, null, reason, Array.Empty<ActivationCall>(), detail);

    public static ActivationOutcome Ran(
        string targetVersion, IReadOnlyList<ActivationCall> calls, string? hostFailure, bool stopping)
    {
        var (verdict, reason) = ActivationVerdictFunction.Decide(targetVersion, calls, hostFailure, stopping);
        return new(targetVersion, verdict, null, calls, reason) { HostFailure = hostFailure };
    }
}
