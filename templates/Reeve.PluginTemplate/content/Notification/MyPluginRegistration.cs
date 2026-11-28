using Reeve.PluginAbstractions;

namespace Acme.MyPlugin;

public sealed class MyPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new MyPluginFactory()];
}
