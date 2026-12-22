namespace Reeve.Infrastructure.Plugins.Runtime;

public interface IPluginRuntimeState
{
    TypeRuntimeState Read(string pluginTypeId);
}
