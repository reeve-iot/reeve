using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class PermissivePluginGenerationGuard : IPluginGenerationGuard
{
    public static readonly PermissivePluginGenerationGuard Instance = new();

    public Reeve.Cluster.IGeneration? BeginBuild() => null;

    public bool TryRegister(Guid instanceId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

    public bool TryArm(string pluginTypeId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

    public IPluginDispatchView OpenDispatch() => AdmitAll.Instance;

    private sealed class AdmitAll : IPluginDispatchView
    {
        public static readonly AdmitAll Instance = new();

        public bool Admits(Guid instanceId, string pluginTypeId, long? runningConfigRevision) => true;

        public bool GrantIsCurrent<TState>(
            Guid repositoryId, string pluginTypeId, TState held,
            Func<TState, (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?, bool> matches) => true;

        public void Dispose()
        {
        }
    }
}

internal static class PermissivePluginGenerationGuardServices
{
    public static IServiceCollection AddPermissivePluginGenerationGuard(this IServiceCollection services)
    {
        services.RemoveAll<IPluginGenerationGuard>();
        services.RemoveAll<IPoolAssignments>();
        services.AddSingleton<IPoolAssignments>(new FixedPoolAssignments());
        services.RemoveAll<Reeve.Application.ReplicaStatus.IPoolHostTable>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.IPoolHostTable>(new UnknownPoolHostTable());
        services.TryAddSingleton<Reeve.Cluster.IClusterGenerations>(new NoClusterGenerations());
        return services.AddSingleton<IPluginGenerationGuard>(PermissivePluginGenerationGuard.Instance);
    }
}

internal sealed class UnknownPoolHostTable : Reeve.Application.ReplicaStatus.IPoolHostTable
{
    public Task<Reeve.Application.ReplicaStatus.PoolHosts> ReadAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Reeve.Application.ReplicaStatus.PoolHosts.NotKnown);
}

internal sealed class NoClusterGenerations : Reeve.Cluster.IClusterGenerations
{
    public Reeve.Cluster.IGeneration? Current => null;

    public Reeve.Cluster.IGeneration? TryPin() => null;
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

    public async Task<PluginInstanceRow?> LoadForStartAsync(Guid id, Reeve.Cluster.IGeneration? generation, CancellationToken ct)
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

internal static class PluginGrantReconcilerTestExtensions
{
    public static async Task<int> ReconcileAsync(
        this PluginGrantReconciler reconciler, IPluginGrantStore store, CancellationToken cancellationToken) =>
        (await reconciler.PassAsync(store, cancellationToken).ConfigureAwait(false)).Reloaded;
}
