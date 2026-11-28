using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Repositories.Reconciling;

public sealed class IndexesReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    public const string Type = "indexes";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var rows = await db.Set<ResourceIndex>().AsNoTracking().ToListAsync(cancellationToken);
        return new ReconcileResult(Build(rows));
    }

    internal static IndexesConfig Build(IEnumerable<ResourceIndex> rows) =>
        new(rows.Select(i => new IndexConfig(i.Id, i.Name, i.Url, i.Branch, i.Priority, i.Enabled, i.CredentialId)).ToList());
}
