using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Reconciling;

namespace Reeve.Tests.Shared;

internal sealed class IndexesConfigFromRows(ReeveDbContext db) : IFeatureConfig<IndexesConfig>
{
    public string Feature => FeatureKeys.Indexes;

    public bool IsManaged => false;

    public IndexesConfig? TryGet() => IndexesConfigGroup.Build(db.ResourceIndexes.AsNoTracking().ToList());

    public void EnsureWritable()
    {
    }
}
