using Reeve.Contracts.Devices;

namespace Reeve.Contracts.Devices;

public sealed record LogicalDeviceChangedEvent(Guid LogicalDeviceId, LogicalDeviceDto Snapshot);

public sealed record LogicalDeviceRemovedEvent(Guid LogicalDeviceId);

public sealed record LogicalDeviceActiveSourceChangedEvent(Guid LogicalDeviceId, Guid? ActiveSourceId);

/// <summary>One physical device was removed. <paramref name="LogicalDeviceRemoved"/> is true when it was
/// the last source and its logical device went with it — the client then evicts both rows, not one.</summary>
public sealed record PhysicalDeviceRemovedEvent(Guid DeviceSourceId, Guid LogicalDeviceId, bool LogicalDeviceRemoved);
