using Orleans;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

[GenerateSerializer, Alias("reeve.pool.SupervisorState")]
internal sealed class SupervisorState
{
    [Id(1)]
    public List<PersistedInstance> Instances { get; set; } = [];

    [Id(2)]
    public Guid Lineage { get; set; }

    [Id(3)]
    public long Epoch { get; set; }

    public bool Matches(SupervisorState other) =>
        Lineage == other.Lineage && Epoch == other.Epoch && Instances.SequenceEqual(other.Instances);
}

[GenerateSerializer, Alias("reeve.pool.PersistedWant")]
internal enum PersistedWant
{
    Wanted = 0,
    Unwanted = 2,
}

[GenerateSerializer, Alias("reeve.pool.PersistedPhase")]
internal enum PersistedPhase
{
    Idle,
    BackingOff,
    Refused,
    Unknown,
    Starting,
}

[GenerateSerializer, Immutable, Alias("reeve.pool.PersistedInstance")]
internal sealed record PersistedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] PersistedWant Want,
    [property: Id(2)] InstanceBuild Build,
    [property: Id(3)] PersistedPhase Phase,
    [property: Id(4)] int Attempts,
    [property: Id(5)] DateTimeOffset? RetryAt,
    [property: Id(7)] string? FaultCode);

internal static class SupervisorSnapshots
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public static SupervisorState Of(Guid lineage, long epoch, IReadOnlyDictionary<Guid, InstanceEntry> entries) =>
        new()
        {
            Lineage = lineage,
            Epoch = epoch,
            Instances = [.. entries.OrderBy(pair => pair.Key).Select(pair => Persisted(pair.Key, pair.Value))],
        };

    public static InstanceEntry Resume(PersistedInstance persisted, DateTimeOffset now) =>
        new(WantOf(persisted.Want), persisted.Build, ResumedPhase(persisted, now));

    private static InstancePhase ResumedPhase(PersistedInstance persisted, DateTimeOffset now) => (persisted.Want, persisted.Phase) switch
    {
        (PersistedWant.Wanted, PersistedPhase.Idle) => new InstancePhase.Absent(),
        (PersistedWant.Wanted, PersistedPhase.BackingOff) => new InstancePhase.BackingOff(
            persisted.Attempts,
            persisted.RetryAt ?? DateTimeOffset.MinValue,
            persisted.Build,
            ResumedFault(persisted.FaultCode)),
        (PersistedWant.Wanted, PersistedPhase.Starting) => InstanceMachine.InterruptedStart(persisted.Attempts, persisted.Build, now),
        (PersistedWant.Wanted, PersistedPhase.Refused) => new InstancePhase.Refused(
            ResumedFault(persisted.FaultCode),
            persisted.Build,
            persisted.RetryAt ?? DateTimeOffset.MinValue),
        (PersistedWant.Wanted, PersistedPhase.Unknown) when persisted.RetryAt is { } retryAt => new InstancePhase.Unknown(
            ResumedFault(persisted.FaultCode),
            new InstancePhase.BackingOff(persisted.Attempts, retryAt, persisted.Build, ResumedFault(persisted.FaultCode))),
        _ => new InstancePhase.Unknown(ResumedFault(persisted.FaultCode), new InstancePhase.Absent()),
    };

    private static PersistedInstance Persisted(Guid instanceId, InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.Starting starting when starting.On == entry.Build => Record(instanceId, entry, PersistedPhase.Starting, starting.Attempts),
        InstancePhase.BackingOff backingOff => Record(instanceId, entry, PersistedPhase.BackingOff, backingOff.Attempts, backingOff.RetryAt, backingOff.Fault.Code),
        InstancePhase.Refused refused => Record(instanceId, entry, PersistedPhase.Refused, 0, refused.RetryAt, refused.Fault.Code),
        InstancePhase.Unknown unknown => Unfinished(instanceId, entry, unknown.After),
        InstancePhase.Stopping stopping => Unfinished(instanceId, entry, stopping.After),
        InstancePhase.Starting or InstancePhase.Reloading => Record(instanceId, entry, PersistedPhase.Starting),
        _ => Record(instanceId, entry, PersistedPhase.Idle),
    };

    private static PersistedInstance Unfinished(Guid instanceId, InstanceEntry entry, InstancePhase after) => after is InstancePhase.BackingOff backingOff && backingOff.FailedOn == entry.Build
        ? Record(instanceId, entry, PersistedPhase.Unknown, backingOff.Attempts, backingOff.RetryAt, backingOff.Fault.Code)
        : Record(instanceId, entry, PersistedPhase.Unknown);

    private static PersistedInstance Record(Guid instanceId, InstanceEntry entry, PersistedPhase phase, int attempts = 0, DateTimeOffset? retryAt = null, string? faultCode = null) =>
        new(instanceId, WantOf(entry.Want), entry.Build, phase, attempts, retryAt, faultCode);

    private static Want WantOf(PersistedWant want) => want == PersistedWant.Wanted ? Want.Wanted : Want.Unwanted;

    private static PersistedWant WantOf(Want want) => want == Want.Wanted ? PersistedWant.Wanted : PersistedWant.Unwanted;

    private static Fault ResumedFault(string? code) =>
        new(code ?? InstanceFaults.Resumed, "The supervisor restarted; the reason of the earlier failure is in the pool log.", NoData);
}
