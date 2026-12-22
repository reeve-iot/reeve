using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGrantConvergence
{
    Task<bool> RunAsync(PluginConfig config, CancellationToken superseded);
}

internal sealed class PluginGrantConvergence(
    PluginGrantReconciler grantReconciler,
    IPooledInstances pooledInstances,
    PluginRuntimeRecords runtimeRecords,
    ILogger<PluginGrantConvergence> logger) : IPluginGrantConvergence
{
    public async Task<bool> RunAsync(PluginConfig config, CancellationToken superseded)
    {
        if (!await runtimeRecords.WaitForBootAsync(superseded).ConfigureAwait(false))
            return true;
        pooledInstances.ResetBackoffs();

        try
        {
            return !(await grantReconciler.PassAsync(new GenerationPluginGrantStore(config.Grants), superseded).ConfigureAwait(false)).Unsettled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Plugin grant convergence: re-checking the alert subscribers failed; trying again later.");
            return false;
        }
    }
}
