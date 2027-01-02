namespace Reeve.Infrastructure.Devices;

internal sealed record RemovedDevice(Guid Id, string Name);

internal sealed record DeviceRemoved(IReadOnlyList<RemovedDevice> Devices)
{
    public IReadOnlyList<Guid> Ids() => [.. Devices.Select(device => device.Id)];
}
