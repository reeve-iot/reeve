using Reeve.PluginAbstractions;

namespace Acme.MyPlugin;

public sealed class MyPluginRegistration : ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => [new MyPluginFactory()];
}
