using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class PermissivePluginGenerationGuard : IPluginGenerationGuard
{
    public static readonly PermissivePluginGenerationGuard Instance = new();

    public PluginConfig? BeginBuild() => null;

    public bool TryRegister(Guid instanceId, PluginConfig? builtOn, Func<bool> publish) => publish();

    public bool TryArm(string pluginTypeId, PluginConfig? builtOn, Func<bool> publish) => publish();
}

internal static class PermissivePluginGenerationGuardServices
{
    public static IServiceCollection AddPermissivePluginGenerationGuard(this IServiceCollection services, params string[] placedInDefault)
    {
        services.RemoveAll<IPluginGenerationGuard>();
        services.RemoveAll<IPoolAssignments>();
        services.AddSingleton<IPoolAssignments>(FixedPoolAssignments.Placing(placedInDefault));
        if (services.All(service => service.ServiceType != typeof(Reeve.Cluster.IClusterGenerations)))
        {
            services.RemoveAll<IConfigView<PluginConfig>>();
        }

        services.TryAddSingleton<IConfigView<PluginConfig>>(new NoPluginConfig());
        return services.AddSingleton<IPluginGenerationGuard>(PermissivePluginGenerationGuard.Instance);
    }
}

internal sealed class NoPluginConfig : IConfigView<PluginConfig>
{
    public PluginConfig? TryGet() => null;
}

internal sealed class TablePluginInstanceRowStore(IServiceScopeFactory scopeFactory) : IPluginInstanceRowStore
{
    public async Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.PluginInstances.AsNoTracking().Where(p => p.IsEnabled)
            .Select(p => new { p.Id, p.PluginTypeId }).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(row => (row.Id, row.PluginTypeId)).ToList();
    }

    public async Task<PluginInstanceRow?> LoadForStartAsync(Guid id, PluginConfig? generation, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstances.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => (PluginInstanceRow?)new PluginInstanceRow(p.PluginTypeId, p.IsEnabled, p.ConfigRevision))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }
}
