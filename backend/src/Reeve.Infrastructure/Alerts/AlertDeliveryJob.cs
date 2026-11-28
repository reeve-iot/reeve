using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertDeliveryJob(
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    ILogger<AlertDeliveryJob> logger) : IOwnedJob
{
    public const string Key = "alert-delivery";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        var lastPurge = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(Interval);
        while (!stop.IsCancellationRequested)
        {
            try { lastPurge = await RunOnceAsync(context, lastPurge, stop).ConfigureAwait(false); }
            catch (OwnershipLostException) { return; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Alert delivery pass failed."); }
            try { await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
    }

    internal async Task<DateTimeOffset> RunOnceAsync(OwnedContext context, DateTimeOffset lastPurge, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<AlertDeliveryDispatcher>();
        var now = clock.UtcNow;
        await dispatcher.RunOnceAsync(now, context, cancellationToken).ConfigureAwait(false);
        if (now - lastPurge < PurgeInterval) return lastPurge;
        await dispatcher.PurgeAsync(cancellationToken).ConfigureAwait(false);
        return now;
    }
}
