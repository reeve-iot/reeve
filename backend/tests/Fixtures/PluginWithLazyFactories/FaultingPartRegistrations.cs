using ReeveWorkflow.Abstractions;
using Reeve.PluginAbstractions;

namespace PluginWithLazyFactories;

public sealed class FaultingBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        throw new InvalidOperationException("Fixture: listing the blocks throws.");
}

public sealed class FaultingTriggerRegistration : ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() =>
        throw new InvalidOperationException("Fixture: listing the triggers throws.");
}
