namespace Reeve.Infrastructure.Devices.Grains;

public readonly record struct AskedDevice(Guid LogicalDeviceId, IReadOnlyCollection<Guid> SourceIds);

public interface ILiveDeviceStates
{
    Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
        IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
        Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken);

    UnwrittenDeviceStates Unwritten();

    Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command);

    Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds);
}
