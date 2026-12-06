using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class PoolTriggerRegistration : ITriggerPluginRegistration
{
    public const string ConstructionMark = "POOL_TRIGGER_REGISTRATION_MARK";
    public const string ListingMark = "POOL_TRIGGER_LISTING_MARK";

    public PoolTriggerRegistration()
    {
        if (Environment.GetEnvironmentVariable(ConstructionMark) is not null)
        {
            throw new InvalidOperationException("Fixture: constructing this trigger registration throws.");
        }
    }

    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() =>
        Environment.GetEnvironmentVariable(ListingMark) is not null
            ? throw new InvalidOperationException("Fixture: listing this trigger registration's factories throws.")
            : [new PoolFlakyMetadataTriggerFactory(), new PoolDescribedTriggerFactory()];
}
