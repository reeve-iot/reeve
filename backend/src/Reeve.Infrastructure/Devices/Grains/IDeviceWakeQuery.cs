namespace Reeve.Infrastructure.Devices.Grains;

[Flags]
internal enum DeviceWakeParts
{
    Sources = 1,
    WaitingRuns = 2,
    Commands = 4,
}

internal sealed record StoredDeviceSource(
    Guid SourceId,
    string? RawPayloadJson,
    string? TypedStateJson,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset? ObservedAtUtc,
    long StateVersion);

internal sealed record StoredDeviceRuns(WaitingRun[] Waiting, Guid[] Undeclared)
{
    public static StoredDeviceRuns None { get; } = new([], []);
}

internal sealed record DeviceWake(StoredDeviceSource[] Sources, StoredDeviceRuns Runs, FinishedDeviceCommand[] Commands);

internal interface IDeviceWakeQuery
{
    Task<IReadOnlyDictionary<Guid, DeviceWake>> LoadAsync(IReadOnlyDictionary<Guid, DeviceWakeParts> asked);
}
