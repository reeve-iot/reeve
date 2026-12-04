using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolOutputsBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.outputs";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Mode", "Mode", PortValueType.String, false),
    ];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Text", "Text", PortValueType.String, false),
        new("Count", "Count", PortValueType.Int, false),
        new("When", "When", PortValueType.DateTime, false),
        new("Items", "Items", PortValueType.Of("Collection<Int>"), false),
        new("Nothing", "Nothing", PortValueType.Of("String?"), false),
        new("Payload", "Payload", PortValueType.Json, false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolOutputsBlock();
}

public sealed class PoolOutputsBlock : IWorkflowBlockPlugin
{
    public const string BigMarker = "POOL_BIG_OUTPUT_MARKER";

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var mode = inputs.TryGetValue("Mode", out var value) ? value as string : null;
        IReadOnlyDictionary<string, object?> outputs = mode switch
        {
            "unserializable" => new Dictionary<string, object?> { ["Text"] = new Action(() => { }) },
            "big" => new Dictionary<string, object?> { ["Text"] = BigMarker + new string('x', 5 * 1024 * 1024) },
            "extra" => new Dictionary<string, object?> { ["Text"] = "x", ["Undeclared"] = 7L },
            _ => new Dictionary<string, object?>
            {
                ["Text"] = "typed",
                ["Count"] = 5L,
                ["When"] = new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.FromHours(1)),
                ["Items"] = new List<long> { 1, 2 },
                ["Nothing"] = null,
                ["Payload"] = new Dictionary<string, object?> { ["a"] = 1, ["b"] = new[] { "x", "y" } },
            },
        };
        return Task.FromResult(outputs);
    }
}
