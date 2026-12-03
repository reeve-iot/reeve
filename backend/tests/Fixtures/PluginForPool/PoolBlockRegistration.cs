using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        [new PoolEchoBlockFactory(), new PoolDescribedOnlyBlockFactory(), new PoolSuspendingBlockFactory(), new PoolFlakyMetadataBlockFactory()];
}
