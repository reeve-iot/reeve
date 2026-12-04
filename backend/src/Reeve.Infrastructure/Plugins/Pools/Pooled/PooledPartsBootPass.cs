using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPartsBootPass(
    PooledPartsRegistrar registrar,
    ISafeModeState safeMode,
    TimeProvider timeProvider,
    ILogger<PooledPartsBootPass> logger) : BackgroundService
{
    internal static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (safeMode.IsActive)
        {
            return;
        }

        await Task.Yield();
        try
        {
            await registrar.RegisterAtBootAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Registering the workflow blocks of the pooled plugin types at boot failed; blocks not yet registered are registered when a pool replica is published.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await registrar.WaitForLateOwnersAsync(stoppingToken).ConfigureAwait(false);
                await registrar.RegisterLateAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Registering the late workflow blocks of the pooled plugin types failed; it is tried again in {Backoff}.", FailureBackoff);
                if (!await WaitOutBackoffAsync(stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> WaitOutBackoffAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FailureBackoff, timeProvider, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
