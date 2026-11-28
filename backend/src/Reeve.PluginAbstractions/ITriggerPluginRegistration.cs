namespace Reeve.PluginAbstractions;

public interface ITriggerPluginRegistration
{
    IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories();
}
