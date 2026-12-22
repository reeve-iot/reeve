using ReeveWorkflow.Abstractions;

namespace PluginWithLazyFactories;

public sealed class FaultingBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        throw new InvalidOperationException("Fixture: listing the blocks throws.");
}
