using Orleans;

namespace Reeve.Infrastructure.Devices.Grains;

[Alias("reeve.device.IDeviceGrain")]
internal interface IDeviceGrain : IGrainWithGuidKey
{
    [Alias("Report")]
    Task<DeviceReportAnswer[]> ReportAsync(DeviceReport[] reports);

    [Alias("Accepted")]
    Task AcceptedAsync(AcceptedDeviceCommand command);

    [Alias("Read")]
    Task<DeviceReading> ReadAsync(Guid[] sourceIds);

    [Alias("Attach")]
    Task<HeldSourceState[]> AttachAsync(WaitingRun run);

    [Alias("Detach")]
    Task DetachAsync(Guid executionId, long waitSequence);

    [Alias("Reset")]
    Task ResetAsync();
}
