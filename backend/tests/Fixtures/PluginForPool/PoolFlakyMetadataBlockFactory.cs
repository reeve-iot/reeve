using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolFlakyMetadataBlockFactory : IWorkflowBlockFactory
{
    public const string MetadataMark = "POOL_BLOCK_METADATA_MARK";

    public string BlockTypeId => "pool-fixture.flaky-metadata";

    public string DisplayName => "Flaky metadata";

    public string Description =>
        Environment.GetEnvironmentVariable(MetadataMark) is null
            ? "Answers its description unless the environment mark is set."
            : throw new InvalidOperationException("Fixture: reading this block's description throws.");

    public string Category => "Pool fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => new PoolEchoBlock();
}
