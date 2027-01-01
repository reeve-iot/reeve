using Orleans;

namespace Reeve.Infrastructure.Devices.Grains;

[GenerateSerializer, Immutable, Alias("reeve.device.DeviceGrainState")]
internal sealed record DeviceGrainState(
    [property: Id(0)] CarriedSource[] Sources,
    [property: Id(1)] WaitingRun[] Waiting,
    [property: Id(2)] CarriedCommand[] Commands,
    [property: Id(3)] CarriedFinishedCommand[] Finished,
    [property: Id(4)] bool HistoryLoaded = false);

[GenerateSerializer, Immutable, Alias("reeve.device.CarriedSource")]
internal sealed record CarriedSource(
    [property: Id(0)] Guid SourceId,
    [property: Id(1)] long Version,
    [property: Id(2)] HeldSourceState? State,
    [property: Id(3)] bool Unstored);

[GenerateSerializer, Immutable, Alias("reeve.device.CarriedCommand")]
internal sealed record CarriedCommand(
    [property: Id(0)] AcceptedDeviceCommand Command,
    [property: Id(1)] TimeSpan Age);

[GenerateSerializer, Immutable, Alias("reeve.device.CarriedFinishedCommand")]
internal sealed record CarriedFinishedCommand(
    [property: Id(0)] FinishedDeviceCommand Command,
    [property: Id(1)] TimeSpan Age);
