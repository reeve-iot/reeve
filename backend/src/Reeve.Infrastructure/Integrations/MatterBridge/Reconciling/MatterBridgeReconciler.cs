using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;

public sealed class MatterBridgeReconciler(ReconcileDbContextFactory contexts, MatterBridgeStateSignal signal) : IReconciler
{
    public const string Type = "matter_bridge";

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        return ResultOf(MatterBridgeState.Build(await MatterBridgeStateLoader.LoadAsync(db, cancellationToken).ConfigureAwait(false)));
    }

    internal ReconcileResult ResultOf(MatterBridgeState state) => new(state)
    {
        Deferred = (_, _) =>
        {
            signal.Raise();
            return Task.CompletedTask;
        },
    };
}
