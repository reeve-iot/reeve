using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using System.Globalization;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal static class PoolLeaseRegistration
{
    internal static IServiceCollection AddPoolLeases(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledLeases(
            sp.GetRequiredService<PoolCalls>(),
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
        if (validity >= PoolDeadlines.MinimumLeaseValidity)
        {
            return ValidateOptionsResult.Success;
        }

        var seconds = validity.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var needed = PoolDeadlines.MinimumLeaseValidity.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        var interval = PoolDeadlines.LeaseCheckInterval.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        return ValidateOptionsResult.Fail(
            $"{ClusterMutexOptions.SectionName} leaves {seconds} s of validity after a renewal interval; pooled plugins check their connection leases every {interval} s and need at least {needed} s.");
    }
}
