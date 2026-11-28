using Reeve.Contracts;

namespace Reeve.Domain.Entities;

public sealed class UserPresenceDevice
{
    private UserPresenceDevice()
    {
    }

    public UserPresenceDevice(Guid logicalDeviceId, Guid userId, DeviceKind deviceKind, string? reporterLabel)
    {
        LogicalDeviceId = logicalDeviceId == Guid.Empty
            ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId))
            : logicalDeviceId;
        UserId = userId == Guid.Empty
            ? throw new ArgumentException("User id is required.", nameof(userId))
            : userId;
        DeviceKind = deviceKind;
        ReporterLabel = reporterLabel;
    }

    public Guid LogicalDeviceId { get; private set; }

    public Guid UserId { get; private set; }

    public DeviceKind DeviceKind { get; private set; }

    public string? ReporterLabel { get; private set; }

    public void Relabel(DeviceKind deviceKind, string? reporterLabel)
    {
        DeviceKind = deviceKind;
        ReporterLabel = reporterLabel;
    }
}
