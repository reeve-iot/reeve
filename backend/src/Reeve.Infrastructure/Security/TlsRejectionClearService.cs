using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed class TlsRejectionClearService(
    OpenTlsRejections open,
    IAlertRegistry alerts,
    IConfigView<OpenAlertState> remembered,
    ILogger<TlsRejectionClearService> logger) : BackgroundService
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

        var active = new List<(OpenTlsRejections.TlsKey, string)>();
        foreach (var alert in state.Active("tls.certificate_rejected"))
        {
            if (alert.Parameters.TryGetValue("subsystem", out var subsystem) && alert.Parameters.TryGetValue("host", out var host))
                active.Add((new OpenTlsRejections.TlsKey(subsystem, DnsHostName.Normalize(host)), alert.Fingerprint));
        }

        open.Replace(active, state.LoadStartedAt);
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
                    logger.LogWarning(exception, "A certificate rejection alert could not be cleared; the next accepted handshake retries.");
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
