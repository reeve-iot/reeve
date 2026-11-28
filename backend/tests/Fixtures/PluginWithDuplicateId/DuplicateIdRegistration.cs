using Reeve.PluginAbstractions;

namespace PluginWithDuplicateId;

public sealed class DuplicateIdRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
    [
        new StubFactory("duplicate-id", "First"),
        new StubFactory("duplicate-id", "Second"),
    ];
}

internal sealed class StubFactory(string pluginTypeId, string displayName) : IPluginFactory
{
    public string PluginTypeId => pluginTypeId;
    public string DisplayName => displayName;
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
