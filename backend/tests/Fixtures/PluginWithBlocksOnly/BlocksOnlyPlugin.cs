using ReeveWorkflow.Abstractions;

namespace PluginWithBlocksOnly;

public sealed class BlocksOnlyRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        [new CountingBlockFactory(), new NamingBlockFactory()];
}

public sealed class CountingBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "blocks-only.counting";
    public string DisplayName => "Counting";
    public string Description => "Fixture";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Count", "Count", PortValueType.Int, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => new EmptyAnswerBlock();
}

public sealed class NamingBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "blocks-only.naming";
    public string DisplayName => "Naming";
    public string Description => "Fixture";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Name", "Name", PortValueType.String, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => new EmptyAnswerBlock();
}

public sealed class EmptyAnswerBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
}
