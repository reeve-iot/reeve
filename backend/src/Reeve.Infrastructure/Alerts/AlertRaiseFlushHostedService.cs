using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertRaiseFlushHostedService(
    CoalescingAlertRegistry registry,
    ILogger<AlertRaiseFlushHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            await FlushAsync(stoppingToken).ConfigureAwait(false);
            try { await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try { await registry.FlushAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) { logger.LogWarning(exception, "Buffered alert raises were not written at shutdown."); }
    }

    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        try { await registry.FlushAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested) { logger.LogError(exception, "Buffered alert raises were not written."); }
    }
}
