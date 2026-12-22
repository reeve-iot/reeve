using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Security.Reconciling;

public sealed class EgressReconciler(
    ReconcileDbContextFactory contexts, IManagedFeatures managed, ILogger<EgressReconciler> logger) : IReconciler
{
    public const string Type = "egress";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        if (managed.Keys.Contains(FeatureKeys.Egress)) return new ReconcileResult(EgressAllowlistSnapshot.Empty);
        using var db = contexts.Create(context);
        return new ReconcileResult(EgressAllowlistSnapshot.Build(await EgressConfigGroup.LoadAsync(db, cancellationToken), logger));
    }
}
