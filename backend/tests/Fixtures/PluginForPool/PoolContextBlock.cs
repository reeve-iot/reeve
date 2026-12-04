using System.Globalization;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolContextBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.context";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Report", "Report", PortValueType.Of("Map<String,String>"), false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolContextBlock();
}

public sealed class PoolContextBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var report = new Dictionary<string, string>
        {
            ["NodeId"] = context.NodeId ?? "null",
            ["ExecutionId"] = context.ExecutionId.ToString("D"),
            ["UserId"] = context.UserId.ToString("D"),
            ["DeclaredOutputs"] = string.Join(",", context.DeclaredOutputs),
            ["Types"] = context.Types.Count.ToString(CultureInfo.InvariantCulture),
            ["Logger"] = context.Logger is null ? "null" : "set",
            ["Service"] = context.Services.GetService(typeof(string)) is null ? "null" : "set",
            ["Granted"] = string.Join(",", context.HostServices!.GrantedPermissions.Order(StringComparer.Ordinal)),
            ["Cache"] = context.HostServices.TryGet<IPluginDistributedCache>() is null ? "null" : "set",
            ["Settings"] = context.HostServices.TryGet<ISettingsStoreAccess>() is null ? "null" : "set",
            ["HasCache"] = context.HostServices.Has<IPluginDistributedCache>().ToString(),
            ["Expression"] = Message(() => context.Expressions.Evaluate("1", new Dictionary<string, object?>())),
            ["SubCanvas"] = await MessageAsync(() => context.SubCanvasExecutor!.ExecuteAsync("Body", new Dictionary<string, object?>(), cancellationToken)),
            ["TrySubCanvas"] = await MessageAsync(() => context.SubCanvasExecutor!.TryExecuteAsync("Body", new Dictionary<string, object?>(), cancellationToken)),
        };
        return new Dictionary<string, object?> { ["Report"] = report };
    }

    private static string Message(Action action)
    {
        try
        {
            action();
            return "none";
        }
        catch (Exception exception)
        {
            return exception.GetType().Name + ": " + exception.Message;
        }
    }

    private static async Task<string> MessageAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "none";
        }
        catch (Exception exception)
        {
            return exception.GetType().Name + ": " + exception.Message;
        }
    }
}
