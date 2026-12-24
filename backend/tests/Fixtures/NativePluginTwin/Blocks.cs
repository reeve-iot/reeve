using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace NativePluginTwin;

public sealed class TwinBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
    [
        new TwinBlockFactory("block.echo", TwinBlocks.EchoAsync, [Port("count", "Int"), Port("ratio", "Number?"), Port("names", "Collection<String>"), Port("device", "Device")]),
        new TwinBlockFactory("block.run", TwinBlocks.RunAsync),
        new TwinBlockFactory("block.outputs", TwinBlocks.OutputsAsync, [Port("mode", "String")]),
        new TwinBlockFactory("block.fail", TwinBlocks.FailAsync, [Port("kind", "String"), Port("code", "String?"), Port("message", "String"), Port("type", "String?")]),
        new TwinBlockFactory("block.secret", TwinBlocks.SecretAsync, [Port("input", "String"), Port("headers", "Map<String,String>"), Port("twice", "Boolean"), Port("raise", "Boolean")]),
        new TwinBlockFactory("block.wait", TwinBlocks.WaitAsync, [Port("log", "Boolean")]),
        new TwinBlockFactory("block.meet", TwinBlocks.MeetAsync, [Port("count", "Int")]),
    ];

    private static BlockPortDefinition Port(string name, string type) =>
        new(name, name, PortValueType.OfDeclaration(type), IsRequired: false);
}

internal delegate Task<IReadOnlyDictionary<string, object?>> TwinBlockBody(
    IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken);

internal sealed class TwinBlockFactory(string blockTypeId, TwinBlockBody body, IReadOnlyCollection<BlockPortDefinition>? inputs = null) : IWorkflowBlockFactory
{
    public string BlockTypeId => blockTypeId;

    public string DisplayName => blockTypeId;

    public string Description => blockTypeId;

    public string Category => "Test";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => inputs ?? [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => new TwinBlock(body);
}

internal sealed class TwinBlock(TwinBlockBody body) : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        body(inputs, context, cancellationToken);
}

public sealed class TwinCodedException(string code, string message) : Exception(message), IWorkflowCodedException
{
    public string Code => code;
}

internal static class TwinBlocks
{
    private static readonly ConcurrentDictionary<long, Meeting> Meetings = new();

    public static Task<IReadOnlyDictionary<string, object?>> EchoAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult(inputs);

    public static Task<IReadOnlyDictionary<string, object?>> RunAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Outputs(
            ("declaredOutputs", context.DeclaredOutputs),
            ("executionId", context.ExecutionId),
            ("nodeId", context.NodeId),
            ("userId", context.UserId),
            ("year", context.HostServices!.TryGet<IScriptHostServices>()!.Time.GetUtcNow().Year));

    public static Task<IReadOnlyDictionary<string, object?>> OutputsAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        inputs["mode"] is "typed"
            ? Outputs(
                ("at", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))),
                ("count", 7),
                ("flag", true),
                ("id", Guid.Parse("0b1f2a3c-1111-2222-3333-444455556666")),
                ("list", new object?[] { 1, null, "a" }),
                ("map", new Dictionary<string, object?> { ["Deep"] = new[] { true } }),
                ("nothing", null),
                ("ratio", 2.5),
                ("text", "grün \"1\"\n"),
                ("whole", 100.0))
            : Outputs(("good", 1), ("bad", (Action)(() => { })));

    public static Task<IReadOnlyDictionary<string, object?>> FailAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var message = (string)inputs["message"]!;
        throw (string)inputs["kind"]! switch
        {
            "Coded" => new TwinCodedException((string)inputs["code"]!, message),
            "Http" => new HttpRequestException(message),
            "TaskCancelled" => new TaskCanceledException(message),
            _ => new InvalidOperationException(message),
        };
    }

    public static async Task<IReadOnlyDictionary<string, object?>> SecretAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var input = (string)inputs["input"]!;
        var headers = (IReadOnlyDictionary<string, string>)inputs["headers"]!;
        var times = inputs.GetValueOrDefault("twice") is true ? 2 : 1;
        try
        {
            var reveals = Enumerable.Range(0, times).Select(_ => context.Secrets.RevealAsync(input, headers, cancellationToken).AsTask()).ToList();
            return await Outputs(("values", await Task.WhenAll(reveals)));
        }
        catch (Exception exception) when (inputs.GetValueOrDefault("raise") is not true)
        {
            return await Outputs(("message", exception.Message), ("workflowCode", (exception as IWorkflowCodedException)?.Code));
        }
    }

    public static async Task<IReadOnlyDictionary<string, object?>> WaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        context.Logger.LogInformation("waiting");
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return await Outputs(("late", true));
    }

    public static async Task<IReadOnlyDictionary<string, object?>> MeetAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        context.Logger.LogInformation("arrived");
        var meeting = Meetings.GetOrAdd((long)inputs["count"]!, count => new Meeting(count));
        await meeting.ArriveAsync().WaitAsync(cancellationToken);
        return await Outputs(("met", true));
    }

    private static Task<IReadOnlyDictionary<string, object?>> Outputs(params (string Name, object? Value)[] outputs) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(outputs.ToDictionary(output => output.Name, output => output.Value));

    private sealed class Meeting(long count)
    {
        private readonly TaskCompletionSource met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long arrived;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref arrived) == count)
            {
                met.SetResult();
            }

            return met.Task;
        }
    }
}
