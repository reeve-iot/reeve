using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledTypeRelease
{
    void Release(string pluginTypeId);
}

internal sealed class PooledTypeRelease(
    IPooledPluginTypes types,
    IPooledScopes scopes,
    PooledPartsRegistrar parts,
    ILogger<PooledTypeRelease> logger) : IPooledTypeRelease
{
    public void Release(string pluginTypeId)
    {
        parts.Forget(pluginTypeId);
        if (!types.RunsInPool(pluginTypeId))
        {
            return;
        }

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
