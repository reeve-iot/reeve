namespace Reeve.Infrastructure.Plugins;

public interface IPluginCapabilitySource
{
    T? TryGetCapability<T>()
        where T : class;
}
