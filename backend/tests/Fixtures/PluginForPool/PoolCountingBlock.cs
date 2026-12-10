using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolCountingBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.counting";

    private static int factories;
    private static int blocks;

    public static string Statics => $"{Volatile.Read(ref factories)}:{Volatile.Read(ref blocks)}";

    private readonly int factoryNumber = Interlocked.Increment(ref factories);

    public override IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Factory", "Factory", PortValueType.Int, false),
        new("Block", "Block", PortValueType.Int, false),
        new("Process", "Process", PortValueType.Int, false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolCountingBlock(factoryNumber, Interlocked.Increment(ref blocks));
}

public sealed class PoolCountingBlock(int factory, int block) : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(
            new Dictionary<string, object?> { ["Factory"] = (long)factory, ["Block"] = (long)block, ["Process"] = (long)Environment.ProcessId });
}
