using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public interface IDeviceStateWriteFeed
{
    void Subscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler);

    void Unsubscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler);
}
