namespace Reeve.PluginAbstractions;

public interface IDeviceStateFeed
{
    void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler);
    void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler);
}
