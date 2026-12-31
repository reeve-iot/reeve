using Orleans;

namespace Reeve.Infrastructure.Devices.Grains;

[Alias("reeve.device.IDeviceGrain")]
internal interface IDeviceGrain : IGrainWithGuidKey
{
    [Alias("Report"), ResponseTimeout("00:00:02")]
    Task<DeviceReportAnswer[]> ReportAsync(DeviceReport[] reports);

    [Alias("Accepted"), ResponseTimeout("00:00:02")]
    Task AcceptedAsync(AcceptedDeviceCommand command);

    [Alias("Finished"), ResponseTimeout("00:00:02")]
    Task FinishedAsync(FinishedDeviceCommand command);

    [Alias("Read"), ResponseTimeout("00:00:02")]
    Task<DeviceReading> ReadAsync(Guid[] sourceIds);

    [Alias("Attach"), ResponseTimeout("00:00:02")]
    Task<HeldSourceState[]> AttachAsync(WaitingRun run);

    [Alias("Detach"), ResponseTimeout("00:00:02")]
    Task DetachAsync(Guid executionId, long waitSequence);

    [Alias("Reset"), ResponseTimeout("00:00:02")]
    Task ResetAsync();
}
