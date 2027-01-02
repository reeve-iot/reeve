namespace Reeve.Infrastructure.Devices;

internal sealed record DeviceRemoved(IReadOnlyList<Guid> DeviceIds);
