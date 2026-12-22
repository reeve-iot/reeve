using Orleans;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

[GenerateSerializer, Alias("reeve.pool.SupervisorState")]
internal sealed class SupervisorState
{
    [Id(0)]
    public long Generation { get; set; }

    [Id(1)]
    public List<PersistedInstance> Instances { get; set; } = [];

    [Id(2)]
    public Guid Lineage { get; set; }

    [Id(3)]
    public long Epoch { get; set; }

    public bool Matches(SupervisorState other) =>
        Generation == other.Generation && Lineage == other.Lineage && Epoch == other.Epoch && Instances.SequenceEqual(other.Instances);
}

[GenerateSerializer, Alias("reeve.pool.PersistedWant")]
internal enum PersistedWant
{
    Wanted,
    Held,
    Unwanted,
}

[GenerateSerializer, Alias("reeve.pool.PersistedPhase")]
internal enum PersistedPhase
{
    Idle,
    BackingOff,
    Refused,
    Unknown,
}

[GenerateSerializer, Immutable, Alias("reeve.pool.PersistedInstance")]
internal sealed record PersistedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] PersistedWant Want,
    [property: Id(2)] InstanceBuild Build,
    [property: Id(3)] PersistedPhase Phase,
    [property: Id(4)] int Attempts,
    [property: Id(5)] DateTimeOffset? RetryAt,
    [property: Id(6)] long FailedOnVersion,
    [property: Id(7)] string? FaultCode,
    [property: Id(8)] long Generation,
    [property: Id(9)] long HeldAt,
    [property: Id(10)] long RefusedAt);

internal static class SupervisorSnapshots
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private static readonly Fault Interrupted = new(
        InstanceFaults.Resumed,
        "The pool's supervisor ended while the instance was starting, so the start counts as failed. If this repeats, the plugin or one that starts beside it may be ending the pool process.",
        NoData);

    public static SupervisorState Of(Guid lineage, long epoch, long generation, IReadOnlyDictionary<Guid, InstanceEntry> entries) =>
        new()
        {
            Lineage = lineage,
            Epoch = epoch,
            Generation = generation,
            Instances = [.. entries.OrderBy(pair => pair.Key).Select(pair => Persisted(pair.Key, pair.Value))],
        };

    public static InstanceEntry Resume(PersistedInstance persisted, DateTimeOffset now) =>
        new(WantOf(persisted.Want), persisted.Build, ResumedPhase(persisted, now), persisted.Generation, persisted.HeldAt);

    public static SupervisorState WithoutStartsUnderWay(SupervisorState written) =>
        new()
        {
            Lineage = written.Lineage,
            Epoch = written.Epoch,
            Generation = written.Generation,
            Instances = [.. written.Instances.Select(instance => IsStartUnderWay(instance) ? BeforeStart(instance) : instance)],
        };

    private static bool IsStartUnderWay(PersistedInstance persisted) => persisted is { Phase: PersistedPhase.BackingOff, RetryAt: null };

    private static PersistedInstance BeforeStart(PersistedInstance persisted) => persisted.Attempts > 1
        ? persisted with { Attempts = persisted.Attempts - 1, RetryAt = DateTimeOffset.MinValue }
        : persisted with { Phase = PersistedPhase.Idle, Attempts = 0, FailedOnVersion = 0 };

    private static InstancePhase ResumedPhase(PersistedInstance persisted, DateTimeOffset now) => (persisted.Want, persisted.Phase) switch
    {
        (PersistedWant.Wanted, PersistedPhase.Idle) => new InstancePhase.Absent(),
        (PersistedWant.Wanted, PersistedPhase.BackingOff) when IsStartUnderWay(persisted) => new InstancePhase.BackingOff(
            persisted.Attempts,
            now + StartBackoff.DelayAfter(persisted.Attempts, SupervisorTimings.EnsureInterval),
            persisted.FailedOnVersion,
            Interrupted),
        (PersistedWant.Wanted, PersistedPhase.BackingOff) => new InstancePhase.BackingOff(
            persisted.Attempts,
            persisted.RetryAt ?? DateTimeOffset.MinValue,
            persisted.FailedOnVersion,
            ResumedFault(persisted.FaultCode)),
        (PersistedWant.Wanted, PersistedPhase.Refused) => new InstancePhase.Refused(ResumedFault(persisted.FaultCode), persisted.Build, persisted.RefusedAt),
        (PersistedWant.Wanted, PersistedPhase.Unknown) when persisted.RetryAt is { } retryAt => new InstancePhase.Unknown(
            ResumedFault(persisted.FaultCode),
            new InstancePhase.BackingOff(persisted.Attempts, retryAt, persisted.FailedOnVersion, ResumedFault(persisted.FaultCode))),
        _ => new InstancePhase.Unknown(ResumedFault(persisted.FaultCode), new InstancePhase.Absent()),
    };

    private static PersistedInstance Persisted(Guid instanceId, InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.BackingOff backingOff => Record(instanceId, entry, PersistedPhase.BackingOff, backingOff.Attempts, backingOff.RetryAt, backingOff.FailedOnVersion, backingOff.Fault.Code, 0),
        InstancePhase.Starting starting => StartUnderWay(instanceId, entry, starting.On, starting.Attempts),
        InstancePhase.Reloading reloading => StartUnderWay(instanceId, entry, reloading.On, 0),
        InstancePhase.Refused refused => Record(instanceId, entry, PersistedPhase.Refused, 0, null, 0, refused.Fault.Code, refused.At),
        InstancePhase.Unknown unknown => Unfinished(instanceId, entry, unknown.After),
        InstancePhase.Stopping stopping => Unfinished(instanceId, entry, stopping.After),
        _ => Record(instanceId, entry, PersistedPhase.Idle, 0, null, 0, null, 0),
    };

    private static PersistedInstance StartUnderWay(Guid instanceId, InstanceEntry entry, InstanceBuild on, int attempts) =>
        Record(instanceId, entry, PersistedPhase.BackingOff, attempts + 1, null, on.ConfigurationVersion, null, 0);

    private static PersistedInstance Unfinished(Guid instanceId, InstanceEntry entry, InstancePhase after) => after is InstancePhase.BackingOff backingOff
        ? Record(instanceId, entry, PersistedPhase.Unknown, backingOff.Attempts, backingOff.RetryAt, backingOff.FailedOnVersion, backingOff.Fault.Code, 0)
        : Record(instanceId, entry, PersistedPhase.Unknown, 0, null, 0, null, 0);

    private static PersistedInstance Record(Guid instanceId, InstanceEntry entry, PersistedPhase phase, int attempts, DateTimeOffset? retryAt, long failedOnVersion, string? faultCode, long refusedAt) =>
        new(instanceId, WantOf(entry.Want), entry.Build, phase, attempts, retryAt, failedOnVersion, faultCode, entry.Generation, entry.HeldAt, refusedAt);

    private static Want WantOf(PersistedWant want) => want switch
    {
        PersistedWant.Wanted => Want.Wanted,
        PersistedWant.Held => Want.Held,
        PersistedWant.Unwanted => Want.Unwanted,
        _ => throw new InvalidOperationException($"The persisted want {want} is not a known case."),
    };

    private static PersistedWant WantOf(Want want) => want switch
    {
        Want.Wanted => PersistedWant.Wanted,
        Want.Held => PersistedWant.Held,
        Want.Unwanted => PersistedWant.Unwanted,
        _ => throw new InvalidOperationException($"The want {want} is not a known case."),
    };

    private static Fault ResumedFault(string? code) =>
        new(code ?? InstanceFaults.Resumed, "The supervisor restarted; the reason of the earlier failure is in the pool log.", NoData);
}
