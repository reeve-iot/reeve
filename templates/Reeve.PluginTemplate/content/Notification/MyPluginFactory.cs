using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Acme.MyPlugin;

public sealed class MyPluginFactory : IPluginFactory
{
    public string PluginTypeId => "acme-my-plugin";

    public string DisplayName => "Acme My Plugin";

    public string Description => "Acme Notification plugin generated from the Reeve plugin contribution kit.";

    public PluginCategory Category => PluginCategory.Output;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host) =>
        new MyPlugin(instanceId, config, host);
}
