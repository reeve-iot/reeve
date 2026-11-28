namespace Reeve.PluginAbstractions;

public interface ITypedDeviceStateFeed
{
    void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler);
    void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler);
}
