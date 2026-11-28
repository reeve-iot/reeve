using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ConfigSchemaFixture;

/// <summary>Exports one factory via <see cref="IPluginRegistration"/> with a required config field, so a
/// test can assert the schema survives the round trip to <c>GetPluginTypesAsync</c>.</summary>
public sealed class ConfigSchemaRegistration : IPluginRegistration
{
    public const string PluginTypeId = "config-schema-fixture";

    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ConfigSchemaFactory()];
}

internal sealed class ConfigSchemaFactory : IPluginFactory
{
    public string PluginTypeId => ConfigSchemaRegistration.PluginTypeId;
    public string DisplayName => "Config Schema Fixture";
    public string Description => "Fixture for the native hot-install type-visibility path.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(
            Name: "host",
            Label: "Host",
            Type: PluginConfigFieldType.Text,
            Required: true,
            Sensitive: false,
            DefaultValue: null,
            Description: "Required field — the operator cannot configure the plugin without it."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
