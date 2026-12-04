using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledTypeRelease
{
    void Release(string pluginTypeId);
}

internal sealed class PooledTypeRelease(
    IPooledPluginTypes types,
    IPooledScopes scopes,
    PooledPartsRegistrar parts,
    TriggerPluginRegistry triggerTypes,
    AutomationTriggerReloader triggerReloader,
    ILogger<PooledTypeRelease> logger) : IPooledTypeRelease
{
    public void Release(string pluginTypeId)
    {
        parts.Forget(pluginTypeId);
        if (!types.RunsInPool(pluginTypeId))
        {
            return;
        }

        triggerTypes.UnregisterOwned(pluginTypeId);
        triggerReloader.RequestSyncHere();
        _ = ReleaseAsync(pluginTypeId);
    }

    private async Task ReleaseAsync(string pluginTypeId)
    {
        try
        {
            await scopes.ReleaseTypeAsync(pluginTypeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Releasing the pool's code of the uninstalled plugin type '{PluginTypeId}' failed; it stays loaded until the pool's session ends.",
                pluginTypeId);
        }
    }
}
