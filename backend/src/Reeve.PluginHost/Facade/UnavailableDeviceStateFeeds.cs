using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Facade;

internal static class UnavailableDeviceStateFeeds
{
    public const string Message = "Device state feeds are not available to a plugin that runs in a pool.";
}

internal sealed class UnavailableDeviceStateFeed : IDeviceStateFeed
{
    public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) =>
        throw new NotSupportedException(UnavailableDeviceStateFeeds.Message);

    public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
    {
    }
}

internal sealed class UnavailableTypedDeviceStateFeed : ITypedDeviceStateFeed
{
    public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) =>
        throw new NotSupportedException(UnavailableDeviceStateFeeds.Message);

    public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
    {
    }
}
