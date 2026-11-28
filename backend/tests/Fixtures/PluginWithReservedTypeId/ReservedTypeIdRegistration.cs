using Reeve.PluginAbstractions;

namespace PluginWithReservedTypeId;

/// <summary>A manually-dropped native plugin that claims a RESERVED first route segment under api/plugins,
/// beside a well-behaved sibling in the same assembly so a lane that refuses everything is not mistaken for one that refuses this.</summary>
public sealed class ReservedTypeIdRegistration : IPluginRegistration
{
    public const string ReservedId = "instances";
    public const string SiblingId = "reserved-fixture.sibling";

    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
    [
        new StubFactory(ReservedId, "Shadowing"),
        new StubFactory(SiblingId, "Innocent"),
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
