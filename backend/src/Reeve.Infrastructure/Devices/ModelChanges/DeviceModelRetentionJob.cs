using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed partial class DeviceModelRetentionJob(
    IServiceScopeFactory scopeFactory,
    IOptions<DeviceModelOptions> options,
    TimeProvider time,
    ILogger<DeviceModelRetentionJob> logger) : IOwnedJob
{
    public const string Key = "device-model-retention";
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        var purgeCursor = new RetiredDevicePurgeCursor();
        using var timer = new PeriodicTimer(Interval, time);
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(purgeCursor, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Device model retention failed; retrying after backoff.");
                try { await Task.Delay(options.Value.ErrorBackoff, time, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            }
            try { await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
    }

    private async Task ReconcileAlertsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            await services.GetRequiredService<IDeviceModelAlerts>().ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Device alert reconciliation failed; the next pass retries.");
        }

        try
        {
            await services.GetRequiredService<ICollapseStuckAlerts>().ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Stuck-collapse alert reconciliation failed; the next pass retries.");
        }

        try
        {
            await services.GetRequiredService<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceAutomations>()
                .StopAsync(null, new Dictionary<Guid, string>(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Stopping automations that use removed devices failed; the next pass retries.");
        }

        try
        {
            await services.GetRequiredService<Reeve.Infrastructure.Devices.MissingReferences.MissingReferenceAlerts>()
                .ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Removed-device reference alert reconciliation failed; the next pass retries.");
        }

        try
        {
            await services.GetRequiredService<Reeve.Infrastructure.Devices.MissingReferences.IDeviceKeptForMetersAlerts>()
                .ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Kept-for-meters device alert reconciliation failed; the next pass retries.");
        }

        try
        {
            await services.GetRequiredService<Reeve.Infrastructure.Automations.Triggers.SunTriggerLocationAlert>()
                .ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Sun-trigger location alert reconciliation failed; the next pass retries.");
        }

        try
        {
            await services.GetRequiredService<Reeve.Infrastructure.Automations.ScriptPluginAlert>()
                .ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "C# Script plugin alert reconciliation failed; the next pass retries.");
        }
    }

    internal async Task RunOnceAsync(RetiredDevicePurgeCursor purgeCursor, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        try
        {
            var store = scope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>();
            var removed = await store.DeleteExpiredAsync(options.Value.EventRetention, cancellationToken).ConfigureAwait(false);
            var retired = await scope.ServiceProvider.GetRequiredService<RetiredDevicePurger>()
                .PurgeAsync(options.Value.EventRetention, time.GetUtcNow(), cancellationToken, cursor: purgeCursor).ConfigureAwait(false);
            if (removed > 0 || retired > 0)
                LogModelHistoryPurged(logger, removed, retired);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
                await ReconcileAlertsAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {HistoryCount} device model history rows and {DeviceCount} retired devices.")]
    private static partial void LogModelHistoryPurged(ILogger logger, int historyCount, int deviceCount);
}
