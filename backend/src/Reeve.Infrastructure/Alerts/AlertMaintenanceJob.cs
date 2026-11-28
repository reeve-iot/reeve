using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertMaintenanceJob(
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    IOptions<AlertRetentionOptions> options,
    ILogger<AlertMaintenanceJob> logger) : IOwnedJob
{
    public const string Key = "alert-maintenance";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval);
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Alert maintenance failed."); }
            try { await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
    }

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EfAlertRegistry>()
            .RunMaintenanceAsync(options.Value.Retention, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }
}
