using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration;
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
        services.AddSingleton<IPooledBindingCleanup>(sp => sp.GetRequiredService<PooledLeases>());
        services.AddSingleton<LeaseHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<LeaseHostEndpoints>());
        services.AddSingleton<HolderHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<HolderHostEndpoints>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterMutexOptions>, PoolLeaseMutexOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterMutexOptions>, PoolGraceMutexOptionsValidator>());
        services.AddOptions<ClusterMutexOptions>().ValidateOnStart();
        return services;
    }
}

internal sealed class PoolLeaseMutexOptionsValidator(IOptions<ClusterOptions> cluster) : IValidateOptions<ClusterMutexOptions>
{
    public ValidateOptionsResult Validate(string? name, ClusterMutexOptions options)
    {
        if (!cluster.TryRead(out var clusterOptions))
        {
            return ValidateOptionsResult.Skip;
        }

        var validity = options.TimeToLive - clusterOptions.SafetyMargin - options.RenewInterval;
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

internal sealed class PoolGraceMutexOptionsValidator(IOptions<ClusterOptions> cluster, IOptions<PluginPoolsOptions> pools) : IValidateOptions<ClusterMutexOptions>
{
    public ValidateOptionsResult Validate(string? name, ClusterMutexOptions options)
    {
        if (!cluster.TryRead(out var clusterOptions) || !pools.TryRead(out var poolsOptions))
        {
            return ValidateOptionsResult.Skip;
        }

        var grace = poolsOptions.SessionGrace();
        var validity = options.TimeToLive - clusterOptions.SafetyMargin;
        if (grace > validity)
        {
            return ValidateOptionsResult.Success;
        }

        var graceSeconds = grace.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var validitySeconds = validity.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var exit = PoolDeadlines.SessionEndExit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        return ValidateOptionsResult.Fail(
            $"A pool's grace is {graceSeconds} s ({PoolLiveness.Multiple} × {PluginPoolsOptions.SectionName}:{nameof(PluginPoolsOptions.HeartbeatSeconds)} + {exit} s) and {ClusterMutexOptions.SectionName} gives a holder {validitySeconds} s " +
            $"({ClusterMutexOptions.SectionName}:{nameof(ClusterMutexOptions.TimeToLive)} minus {ClusterOptions.SectionName}:{nameof(ClusterOptions.SafetyMargin)}); the grace must be the longer one. " +
            $"Raise {PluginPoolsOptions.SectionName}:{nameof(PluginPoolsOptions.HeartbeatSeconds)} or lower {ClusterMutexOptions.SectionName}:{nameof(ClusterMutexOptions.TimeToLive)}.");
    }
}
