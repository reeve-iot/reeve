namespace Reeve.PluginAbstractions;

public interface IPluginRegistration
{
    IReadOnlyCollection<IPluginFactory> GetPluginFactories();
}
