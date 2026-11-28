using Reeve.PluginAbstractions;

namespace Acme.MyPlugin;

public sealed class MyPluginFactory : ITriggerPluginFactory
{
    public string TriggerTypeId => "acme-my-plugin";

    public string DisplayName => "Acme My Plugin";

    public string Description => "Acme Trigger plugin generated from the Reeve plugin contribution kit.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new MyPlugin(config);
}
