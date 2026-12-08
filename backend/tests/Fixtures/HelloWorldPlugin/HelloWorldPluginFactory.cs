using Reeve.PluginAbstractions;

namespace Examples.HelloWorldPlugin;

public sealed class HelloWorldPluginFactory : IPluginFactory
{
    public string PluginTypeId => "hello-world";

    public string DisplayName => "Hello World";

    public string Description => "A simple example notification plugin that prints to console and logs.";

    public PluginCategory Category => PluginCategory.Output;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
    ];

    public IReevePlugin Create(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host) =>
        new HelloWorldPlugin(instanceId, config, host);
}
