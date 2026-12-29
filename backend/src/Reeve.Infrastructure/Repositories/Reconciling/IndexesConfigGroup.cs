using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Infrastructure.Repositories.Reconciling;

public static class IndexesConfigGroup
{
    public static IServiceCollection AddIndexesConfigGroup(this IServiceCollection services) =>
        services
            .AddConfigSnapshot<IndexesConfig, IndexesConfig>(
                ConfigGroup.Indexes, (read, ct) => LoadAsync(read.Db, ct), (indexes, _) => indexes)
            .AddConfigReaction<IndexesConfig>(sp =>
            {
                var syncs = sp.GetRequiredService<IRepositorySyncs>();
                return (_, _) => syncs.StartDueAsync();
            });

    internal static async Task<IndexesConfig> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        Build(await db.ResourceIndexes.AsNoTracking().OrderBy(index => index.Id).ToListAsync(cancellationToken));

    internal static IndexesConfig Build(IEnumerable<ResourceIndex> rows) =>
        new(rows.Select(i => new IndexConfig(i.Id, i.Name, i.Url, i.Branch, i.Priority, i.Enabled, i.CredentialId)).ToList());
}
