using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginWithRefusedBlock;

public sealed class RefusedBlockRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new StubFactory()];
}

/// <summary>Declares a <c>Json</c> input, which the workflow library refuses on a block.</summary>
public sealed class RefusedBlockRegistrationOfBlocks : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new JsonInputBlockFactory()];
}

internal sealed class JsonInputBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "refused.json-input";
    public string DisplayName => "Json input";
    public string Description => "Fixture";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [new BlockPortDefinition("Payload", "Payload", PortValueType.OfDeclaration("Json"), IsRequired: true)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Fixture only.");
}

internal sealed class StubFactory : IPluginFactory
{
    public string PluginTypeId => "refused-block";
    public string DisplayName => "Refused block";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
