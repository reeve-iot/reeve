using Orleans;

namespace Reeve.Infrastructure.Devices.Grains;

[GenerateSerializer, Immutable, Alias("reeve.device.HeldSourceState")]
public sealed record HeldSourceState(
    [property: Id(0)] Guid SourceId,
    [property: Id(1)] string? RawPayloadJson,
    [property: Id(2)] string? TypedStateJson,
    [property: Id(3)] DateTimeOffset CapturedAtUtc,
    [property: Id(4)] DateTimeOffset? ObservedAtUtc,
    [property: Id(5)] long StateVersion,
    [property: Id(6)] DateTimeOffset? ReportedAtUtc = null)
{
    public DateTimeOffset ValueAtUtc => ReportedAtUtc ?? ObservedAtUtc ?? CapturedAtUtc;
}

[GenerateSerializer, Immutable, Alias("reeve.device.DeviceReading")]
public sealed record DeviceReading(
    [property: Id(0)] HeldSourceState[] Sources,
    [property: Id(1)] AcceptedDeviceCommand[] Commands,
    [property: Id(2)] WaitingRun[] WaitingRuns,
    [property: Id(3)] FinishedDeviceCommand[]? FinishedCommands = null);
