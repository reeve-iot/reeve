using Reeve.PluginAbstractions;

namespace PluginWithInvalidManifest;

public sealed class InvalidManifestRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
    [
        new EmptyTypeIdFactory(),
    ];
}

internal sealed class EmptyTypeIdFactory : IPluginFactory
{
    public string PluginTypeId => "";
    public string DisplayName => "Invalid — empty PluginTypeId";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
