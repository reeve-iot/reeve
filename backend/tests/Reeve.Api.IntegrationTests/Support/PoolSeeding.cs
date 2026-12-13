using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Api.IntegrationTests;

internal static class PoolSeeding
{
    public const string DefaultPoolId = "default";

    public static async Task SeedDefaultPoolAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var db = services.GetRequiredService<ReeveDbContext>();
        if (!await db.PluginPools.AnyAsync(pool => pool.Id == DefaultPoolId, cancellationToken))
        {
            var pool = new PluginPool(DefaultPoolId, "Default", PoolTokens.Generate().Hash, DateTimeOffset.UtcNow);
            pool.MakeDefault();
            db.PluginPools.Add(pool);
        }

        var boot = services.GetRequiredService<NativePluginBoot>();
        var placed = (await db.PluginPoolAssignments.AsNoTracking().Select(assignment => assignment.PluginTypeId).ToListAsync(cancellationToken))
            .Select(PluginTypeState.Fold)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var typeId in boot.Factories.Keys.Concat(boot.InstancelessPluginTypeIds).Where(typeId => !placed.Contains(PluginTypeState.Fold(typeId))))
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, DefaultPoolId, DateTimeOffset.UtcNow));
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
