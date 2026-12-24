using Reeve.PluginAbstractions;

namespace NativePluginTwin;

public sealed class Registration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new TwinFactory()];
}

public sealed partial class TwinFactory : IPluginFactory
{
    public string PluginTypeId => "suite";

    public string DisplayName => "Suite";

    public string Description => "Does the same as the native plugin of the behaviour suite.";

    public PluginCategory Category => PluginCategory.InputOutput;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new TwinPlugin(instanceId, config, host);
}
