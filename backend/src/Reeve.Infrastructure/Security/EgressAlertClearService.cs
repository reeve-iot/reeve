using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Security;

public sealed class EgressAlertClearService(
    OpenEgressAlerts open,
    IAlertRegistry alerts,
    IConfigView<OpenAlertState> remembered,
    ILogger<EgressAlertClearService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RefreshLoopAsync(stoppingToken), ClearLoopAsync(stoppingToken));

    internal void Refresh()
    {
        if (remembered.TryGet() is not { } state)
        {
            return;
        }

        open.Replace(
            state.Active("egress.denied").Select(alert => OpenEgressAlerts.AlertKey.From(alert.Parameters)).OfType<OpenEgressAlerts.AlertKey>(),
            state.LoadStartedAt);
    }

    internal async Task ClearLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var clear in open.Clears.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (!await alerts.ClearAsync(clear.Fingerprint, clear.RequestedAt, unlessSeenAfter: clear.RequestedAt, cancellationToken: cancellationToken)
                            .ConfigureAwait(false))
                        open.Reopen(clear);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    open.Reopen(clear);
                    logger.LogWarning(exception, "An egress alert could not be cleared; the next allowed call retries.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            do
            {
                Refresh();
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
