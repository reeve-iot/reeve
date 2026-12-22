using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Automations.Reconciling;

public sealed class AutomationReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    public const string Type = "automation";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var (automations, triggers) = await AutomationStateLoader.LoadAsync(db, cancellationToken);
        return new ReconcileResult(AutomationState.Build(automations, triggers));
    }
}
