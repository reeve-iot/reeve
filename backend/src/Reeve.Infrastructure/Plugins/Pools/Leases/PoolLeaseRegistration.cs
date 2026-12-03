using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using System.Globalization;

namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal static class PoolLeaseRegistration
{
    internal static IServiceCollection AddPoolLeases(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledLeases(
            new ResolvedPoolReplicas(sp),
            sp.GetRequiredService<IOptions<ClusterMutexOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PooledLeases>>(),
            sp.GetRequiredService<IHostApplicationLifetime>()));
        services.AddSingleton<IPooledInstanceCleanup>(sp => sp.GetRequiredService<PooledLeases>());
        services.AddSingleton<LeaseHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<LeaseHostEndpoints>());
        services.AddSingleton<HolderHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<HolderHostEndpoints>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterMutexOptions>, PoolLeaseMutexOptionsValidator>());
        services.AddOptions<ClusterMutexOptions>().ValidateOnStart();
        return services;
    }

    private sealed class ResolvedPoolReplicas(IServiceProvider services) : IPoolReplicas
    {
        private IPoolReplicas Replicas => services.GetRequiredService<IPoolReplicas>();

        public PoolReplica? TryGetLocal(string poolId) => Replicas.TryGetLocal(poolId);

        public PoolReplica? Find(PoolReplicaId replicaId) => Replicas.Find(replicaId);

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => Replicas.WaitForLocalAsync(poolId, cancellationToken);

        public void Abandon(PoolReplicaId replicaId, string reason) => Replicas.Abandon(replicaId, reason);
    }
}

internal sealed class PoolLeaseMutexOptionsValidator(IOptions<ClusterOptions> cluster, IOptions<PluginPoolsOptions> pools) : IValidateOptions<ClusterMutexOptions>
{
    public ValidateOptionsResult Validate(string? name, ClusterMutexOptions options)
    {
        if (pools.Value.Default.Types.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }

        var validity = options.TimeToLive - cluster.Value.SafetyMargin - options.RenewInterval;
        if (validity >= PooledLeaseLimits.MinimumValidityAfterRenewal)
        {
            return ValidateOptionsResult.Success;
        }

        var seconds = validity.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var needed = PooledLeaseLimits.MinimumValidityAfterRenewal.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        return ValidateOptionsResult.Fail(
            $"{ClusterMutexOptions.SectionName} leaves {seconds} s of validity after a renewal interval; pooled plugins check their connection leases every 5 s and need at least {needed} s.");
    }
}
