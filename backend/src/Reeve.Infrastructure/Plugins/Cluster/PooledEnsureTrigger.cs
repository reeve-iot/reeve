using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Cluster;

internal static class PooledEnsureTrigger
{
    public static async Task AfterAsync(this Task convergence, IServiceProvider services)
    {
        await convergence.ConfigureAwait(false);
        services.GetService<IPooledInstances>()?.Ensure();
    }
}
