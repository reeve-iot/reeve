using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Household.Reconciling;

public sealed class HomeReconciler(ReconcileDbContextFactory contexts, IManagedFeatures managed) : IReconciler
{
    public const string Type = "home";

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        if (managed.Keys.Contains(FeatureKeys.Home)) return new ReconcileResult(HomeConfigGroup.Unset);
        using var db = contexts.Create(context);
        return new ReconcileResult(await HomeConfigGroup.LoadAsync(db, cancellationToken));
    }
}
