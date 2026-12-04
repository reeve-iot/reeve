using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolThrowingBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.throwing";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Kind", "Kind", PortValueType.String, true),
        new("Code", "Code", PortValueType.String, false),
    ];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public override IWorkflowBlockPlugin Create() => new PoolThrowingBlock();
}

public sealed class PoolCodedException(string code, string message) : Exception(message), IWorkflowCodedException
{
    public string Code => code;
}

public sealed class PoolUnreadableCodeException() : Exception("The code of this exception cannot be read."), IWorkflowCodedException
{
    public string Code => throw new InvalidOperationException("Fixture: reading the code throws.");
}

public sealed class PoolSuspendRequestedException() : Exception("The block asked to suspend the run.");

public sealed class PoolThrowingBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var kind = (string)inputs["Kind"]!;
        var code = inputs.TryGetValue("Code", out var value) ? value as string ?? string.Empty : string.Empty;
        throw kind switch
        {
            "coded" => new PoolCodedException(code, "The block failed with its own code."),
            "unreadable-code" => new PoolUnreadableCodeException(),
            "http" => new HttpRequestException("The block's request failed."),
            "task-cancelled" => new TaskCanceledException("The block's own request timed out."),
            "suspend" => new PoolSuspendRequestedException(),
            "argument" => new ArgumentException("The block was given an argument it refuses."),
            _ => new InvalidOperationException("The block failed."),
        };
    }
}
