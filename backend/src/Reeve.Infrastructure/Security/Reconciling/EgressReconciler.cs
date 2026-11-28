using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Security.Reconciling;

public sealed class EgressReconciler(ReconcileDbContextFactory contexts, EgressAllowlistProvider provider,
    IManagedFeatures managed, ILogger<EgressReconciler> logger) : IReconciler
{
    public const string Type = "egress";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        if (managed.Keys.Contains(FeatureKeys.Egress)) return new ReconcileResult(EgressAllowlistSnapshot.Empty);
        using var db = contexts.Create(context);
        var rows = await db.Set<EgressAllowlistEntry>().AsNoTracking().Where(e => e.Enabled).ToListAsync(cancellationToken);
        return ResultOf(EgressAllowlistSnapshot.Build(rows, logger));
    }

    internal ReconcileResult ResultOf(EgressAllowlistSnapshot state) => new(state)
    {
        Deferred = (generation, _) =>
        {
            generation.TryActivate(Type, () => provider.Install(state));
            return Task.CompletedTask;
        },
    };
}
