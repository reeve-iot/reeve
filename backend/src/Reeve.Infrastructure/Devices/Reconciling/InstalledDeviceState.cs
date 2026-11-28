namespace Reeve.Infrastructure.Devices.Reconciling;

public sealed class InstalledDeviceState
{
    private DeviceState? state;

    internal long VersionOf(Guid logicalDeviceId) => Volatile.Read(ref state)?.VersionOf(logicalDeviceId) ?? 0;

    internal long Build => Volatile.Read(ref state)?.Build ?? 0;

    internal void Install(DeviceState next) => Volatile.Write(ref state, next);
}
