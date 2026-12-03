using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public abstract class PoolExecutionBlockFactory(string id) : IWorkflowBlockFactory
{
    public string BlockTypeId => id;

    public string DisplayName => id;

    public string Description => "A pool fixture block that is executed.";

    public string Category => "Pool fixture";

    public abstract IReadOnlyCollection<BlockPortDefinition> Inputs { get; }

    public abstract IReadOnlyCollection<BlockPortDefinition> Outputs { get; }

    public abstract IWorkflowBlockPlugin Create();
}

public sealed class PoolExecutionBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
    [
        new PoolProbeBlockFactory(),
        new PoolOutputsBlockFactory(),
        new PoolThrowingBlockFactory(),
        new PoolParkingBlockFactory(),
        new PoolRevealBlockFactory(),
        new PoolContextBlockFactory(),
        new PoolCountingBlockFactory(),
        new PoolFacadeBlockFactory(),
    ];
}
