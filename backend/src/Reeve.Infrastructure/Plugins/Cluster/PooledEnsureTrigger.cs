using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Cluster;

internal static class PooledEnsureTrigger
{
    public static void Ask(IServiceProvider services) => services.GetService<IPooledInstances>()?.Ensure();

    public static async Task AfterAsync(this Task convergence, IServiceProvider services)
    {
        try
        {
            await convergence.ConfigureAwait(false);
        }
        finally
        {
            Ask(services);
        }
    }

    public static Task AroundAsync(this Func<Task> convergence, IServiceProvider services)
    {
        Ask(services);
        return convergence().AfterAsync(services);
    }
}
