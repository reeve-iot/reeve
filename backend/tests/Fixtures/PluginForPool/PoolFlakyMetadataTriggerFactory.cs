using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class PoolFlakyMetadataTriggerFactory : ITriggerPluginFactory
{
    public const string MetadataMark = "POOL_TRIGGER_METADATA_MARK";

    public string TriggerTypeId => "pool-fixture.flaky-trigger";

    public string DisplayName =>
        Environment.GetEnvironmentVariable(MetadataMark) is not null
            ? throw new InvalidOperationException("Fixture: reading this trigger's description throws.")
            : "Flaky trigger";

    public string Description => "Throws while its mark is set.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException("Fixture: described only.");
}
