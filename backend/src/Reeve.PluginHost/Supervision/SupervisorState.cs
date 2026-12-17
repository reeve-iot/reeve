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

    public bool Matches(SupervisorState other) =>
        Generation == other.Generation && Instances.SequenceEqual(other.Instances);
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
    [property: Id(7)] string? FaultCode);

internal static class SupervisorSnapshots
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public static SupervisorState Of(long generation, IReadOnlyDictionary<Guid, InstanceEntry> entries) =>
        new()
        {
            Generation = generation,
            Instances = [.. entries.OrderBy(pair => pair.Key).Select(pair => Persisted(pair.Key, pair.Value))],
        };

    public static InstanceEntry Resume(PersistedInstance persisted) => persisted.Want switch
    {
        PersistedWant.Wanted => new InstanceEntry(Want.Wanted, persisted.Build, ResumedPhase(persisted)),
        PersistedWant.Held => new InstanceEntry(Want.Held, persisted.Build, new InstancePhase.StopFailed(ResumedFault(persisted.FaultCode))),
        PersistedWant.Unwanted => new InstanceEntry(Want.Unwanted, persisted.Build, new InstancePhase.StopFailed(ResumedFault(persisted.FaultCode))),
        _ => throw new InvalidOperationException($"The persisted want {persisted.Want} is not a known case."),
    };

    private static InstancePhase ResumedPhase(PersistedInstance persisted) => persisted.Phase switch
    {
        PersistedPhase.Idle => new InstancePhase.Absent(),
        PersistedPhase.BackingOff => new InstancePhase.BackingOff(
            persisted.Attempts,
            persisted.RetryAt ?? DateTimeOffset.MinValue,
            persisted.FailedOnVersion,
            ResumedFault(persisted.FaultCode)),
        PersistedPhase.Refused => new InstancePhase.Refused(ResumedFault(persisted.FaultCode), persisted.Build),
        _ => throw new InvalidOperationException($"The persisted phase {persisted.Phase} is not a known case."),
    };

    private static PersistedInstance Persisted(Guid instanceId, InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.BackingOff backingOff => Record(instanceId, entry, PersistedPhase.BackingOff, backingOff.Attempts, backingOff.RetryAt, backingOff.FailedOnVersion, backingOff.Fault.Code),
        InstancePhase.Refused refused => Record(instanceId, entry, PersistedPhase.Refused, 0, null, entry.Build.ConfigurationVersion, refused.Fault.Code),
        _ => Record(instanceId, entry, PersistedPhase.Idle, 0, null, 0, null),
    };

    private static PersistedInstance Record(Guid instanceId, InstanceEntry entry, PersistedPhase phase, int attempts, DateTimeOffset? retryAt, long failedOnVersion, string? faultCode) =>
        new(instanceId, WantOf(entry.Want), entry.Build, phase, attempts, retryAt, failedOnVersion, faultCode);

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
