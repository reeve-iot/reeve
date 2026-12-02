using System.Text.Json;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed record PoolFixtureText(string DisplayName, string Description);

public sealed class PoolFixtureJsonFactory : IPluginFactory
{
    public string PluginTypeId => "pool-fixture-json";
    public string DisplayName => Text().DisplayName;
    public string Description => Text().Description;
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new InvalidOperationException($"{Text().DisplayName} creates no instance.");

    private static PoolFixtureText Text() => JsonSerializer.Deserialize<PoolFixtureText>(JsonSerializer.Serialize(
        new PoolFixtureText("Pool fixture described from JSON", "A plugin whose factory reads its own type through reflection-based JSON.")))!;
}
