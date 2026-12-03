using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPartsBootPass(
    PooledPartsRegistrar registrar,
    PluginLoadResult loadResult,
    ISafeModeState safeMode,
    ILogger<PooledPartsBootPass> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (safeMode.IsActive)
        {
            return;
        }

        await Task.Yield();
        try
        {
            await registrar.RegisterAtBootAsync(loadResult.PooledBlockOwners, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await registrar.WaitForLateOwnersAsync(stoppingToken).ConfigureAwait(false);
                await registrar.RegisterLateAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Registering the workflow blocks of the pooled plugin types stopped; blocks not yet registered stay absent until the next start.");
        }
    }
}
