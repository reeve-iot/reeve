using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolFacadeBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.facades";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Mode", "Mode", PortValueType.String, false),
    ];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Cached", "Cached", PortValueType.Of("String?"), false),
        new("Settings", "Settings", PortValueType.String, false),
        new("Outcome", "Outcome", PortValueType.String, false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolFacadeBlock();
}

public sealed class PoolFacadeBlock : IWorkflowBlockPlugin
{
    public const string Key = "block-key";

    private static IPluginDistributedCache? kept;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var mode = inputs.TryGetValue("Mode", out var value) ? value as string : null;
        var cache = context.HostServices!.TryGet<IPluginDistributedCache>();
        var outcome = "none";
        if (mode == "keep")
        {
            kept = cache;
            outcome = "kept";
        }
        else if (mode == "use-kept")
        {
            outcome = await UseKeptAsync(cancellationToken);
        }

        return new Dictionary<string, object?>
        {
            ["Cached"] = cache is null ? null : await cache.GetAsync(Key, cancellationToken),
            ["Settings"] = context.HostServices.TryGet<ISettingsStoreAccess>() is null ? "null" : "set",
            ["Outcome"] = outcome,
        };
    }

    private static async Task<string> UseKeptAsync(CancellationToken cancellationToken)
    {
        try
        {
            return "read:" + await kept!.GetAsync(Key, cancellationToken);
        }
        catch (Exception exception)
        {
            return "failed:" + exception.GetType().Name;
        }
    }
}
