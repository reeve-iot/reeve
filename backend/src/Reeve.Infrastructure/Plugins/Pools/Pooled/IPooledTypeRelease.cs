using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledTypeRelease
{
    void Release(string pluginTypeId);
}

internal sealed class PooledTypeRelease(
    IPoolTypeReleases releases,
    IPooledTypeVerification verification,
    PooledPartsRegistrar parts,
    TriggerPluginRegistry triggerTypes,
    AutomationTriggerReloader triggerReloader,
    ILogger<PooledTypeRelease> logger) : IPooledTypeRelease
{
    public void Release(string pluginTypeId)
    {
        verification.Forget(pluginTypeId);
        parts.Forget(pluginTypeId);
        triggerTypes.UnregisterOwned(pluginTypeId);
        triggerReloader.RequestSyncHere();
        _ = ReleaseAsync(pluginTypeId);
    }

    private async Task ReleaseAsync(string pluginTypeId)
    {
        try
        {
            await releases.ReleaseEverywhereAsync(pluginTypeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Releasing the pool's code of the uninstalled plugin type '{PluginTypeId}' failed; it stays loaded until the pool restarts.",
                pluginTypeId);
        }
    }
}
