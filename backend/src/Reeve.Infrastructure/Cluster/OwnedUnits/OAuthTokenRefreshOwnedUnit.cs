using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed class OAuthTokenRefreshOwnedUnit(
    OAuthClientTokenRefreshRunner runner,
    HeldUnitKinds held,
    TimeProvider time,
    ILogger<OAuthTokenRefreshOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "oauth-token-refresh";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly object sync = new();
    private Task? running;

    public Task OnAcquiredAsync(OwnedContext context, CancellationToken stop)
    {
        lock (sync)
        {
            if (stop.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            held.Add(context.Kind);
            return running = Task.Run(() => RunAsync(context, stop), CancellationToken.None);
        }
    }

    public async Task OnLostAsync(OwnedContext context)
    {
        Task? loop;
        lock (sync)
        {
            held.Remove(context.Kind);
            loop = running;
            running = null;
        }

        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }
    }

    private async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try
                {
                    await runner.RefreshDueTokensAsync(context, stop).ConfigureAwait(false);
                }
                catch (OwnershipLostException)
                {
                    return;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    logger.LogError(exception, "OAuth refresh tick failed.");
                }
            }
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }
}
