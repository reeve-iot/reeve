using Reeve.PluginAbstractions;

namespace Examples.HelloWorldPlugin;

public sealed class HelloWorldPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
    [
        new HelloWorldPluginFactory()
    ];
}
