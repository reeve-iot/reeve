using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Cluster;

internal static class PooledEnsureTrigger
{
    public static void Ask(IServiceProvider services) => services.GetService<IPooledInstances>()?.Ensure();
}
