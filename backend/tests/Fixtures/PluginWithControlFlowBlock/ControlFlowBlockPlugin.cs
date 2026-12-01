using ReeveWorkflow.Abstractions;

namespace PluginWithControlFlowBlock;

public sealed class ControlFlowBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        [new LoopBlockFactory(), new CountingBlockFactory()];
}

public sealed class LoopBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "control-flow.loop";
    public string DisplayName => "Loop";
    public string Description => "Fixture";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Count", "Count", PortValueType.Int, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IReadOnlyCollection<string> SubCanvasNames => ["body"];
    public bool OnlyDrivesItsSubCanvases => true;
    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Fixture only.");
}

public sealed class CountingBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "control-flow.counting";
    public string DisplayName => "Counting";
    public string Description => "Fixture";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Count", "Count", PortValueType.Int, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Fixture only.");
}
