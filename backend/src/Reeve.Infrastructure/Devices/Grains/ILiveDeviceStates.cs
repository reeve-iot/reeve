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

    Task FinishedAsync(Guid logicalDeviceId, FinishedDeviceCommand command);

    Task<IReadOnlyList<HeldSourceState>> AttachAsync(Guid logicalDeviceId, WaitingRun run);

    Task DetachAsync(Guid logicalDeviceId, Guid executionId, long waitSequence);

    Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds);
}
