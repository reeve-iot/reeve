using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Automations.Reconciling;

public sealed class AutomationReconciler(ReconcileDbContextFactory contexts, IServiceProvider services) : IReconciler
{
    public const string Type = "automation";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var (automations, triggers) = await AutomationStateLoader.LoadAsync(db, cancellationToken);
        return ResultOf(AutomationState.Build(automations, triggers));
    }

    internal ReconcileResult ResultOf(AutomationState state) => new(state)
    {
        Deferred = (_, _) =>
        {
            services.GetRequiredService<AutomationTriggerReloader>().RequestSyncHere();
            return Task.CompletedTask;
        },
    };
}
