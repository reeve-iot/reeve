using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledTypeRelease
{
    void Release(string pluginTypeId);
}

internal sealed class PooledTypeRelease(
    IPoolTypeReleases releases,
    IPooledTypeVerification verification,
    PooledPartsRegistrar parts,
    ILogger<PooledTypeRelease> logger) : IPooledTypeRelease
{
    public void Release(string pluginTypeId)
    {
        verification.Forget(pluginTypeId);
        parts.Forget(pluginTypeId);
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
