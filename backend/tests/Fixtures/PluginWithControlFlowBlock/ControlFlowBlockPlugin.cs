using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginWithControlFlowBlock;

public sealed class ControlFlowBlockRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new StubFactory()];
}

public sealed class ControlFlowBlockRegistrationOfBlocks : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new LoopBlockFactory()];
}

internal sealed class LoopBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "control-flow.loop";
    public string DisplayName => "Loop";
    public string Description => "Fixture";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [new BlockPortDefinition("Count", "Count", PortValueType.Int, IsRequired: true)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IReadOnlyCollection<string> SubCanvasNames => ["body"];
    public bool OnlyDrivesItsSubCanvases => true;
    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Fixture only.");
}

internal sealed class StubFactory : IPluginFactory
{
    public string PluginTypeId => "control-flow-block";
    public string DisplayName => "Control-flow block";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
