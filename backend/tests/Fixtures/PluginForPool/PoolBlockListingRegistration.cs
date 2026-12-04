using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolBlockListingRegistration : IWorkflowBlockRegistration
{
    public const string ListingMark = "POOL_BLOCK_LISTING_MARK";

    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        Environment.GetEnvironmentVariable(ListingMark) is not null
            ? throw new InvalidOperationException("Fixture: listing this block registration's factories throws.")
            : [];
}
