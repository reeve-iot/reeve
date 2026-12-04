using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolParkingBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.parking";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Probe", "Probe", PortValueType.String, true),
        new("Gate", "Gate", PortValueType.String, false),
    ];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Done", "Done", PortValueType.String, false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolParkingBlock();
}

public sealed class PoolParkingBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var probe = (string)inputs["Probe"]!;
        await File.AppendAllTextAsync(probe, "entered\n", CancellationToken.None);
        try
        {
            if (inputs.TryGetValue("Gate", out var gate) && gate is string path)
            {
                await Task.Run(() => FixtureGates.WaitForFile(path, FixtureGates.Bound, cancellationToken), CancellationToken.None);
            }
            else
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            await File.AppendAllTextAsync(probe, "cancelled\n", CancellationToken.None);
            throw;
        }

        return new Dictionary<string, object?> { ["Done"] = "done" };
    }
}
