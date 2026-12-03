using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolSuspendingBlockFactory : IWorkflowBlockFactory
{
    public const string Id = "pool-fixture.suspending";

    public string BlockTypeId => Id;

    public string DisplayName => "Suspending";

    public string Description => "Asks to suspend the run, which a plugin block may not.";

    public string Category => "Pool fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public bool CanSuspend => true;

    public IWorkflowBlockPlugin Create() => new PoolEchoBlock();
}
