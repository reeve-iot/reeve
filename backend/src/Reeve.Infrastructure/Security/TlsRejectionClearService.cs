using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed class TlsRejectionClearService(
    OpenTlsRejections open,
    IAlertRegistry alerts,
    IServiceScopeFactory scopeFactory,
    ILogger<TlsRejectionClearService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RefreshLoopAsync(stoppingToken), ClearLoopAsync(stoppingToken));

    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var readStartedAt = OpenTlsRejections.BeginRefresh();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.AlertRows.AsNoTracking()
            .Where(row => row.Kind == "tls.certificate_rejected" && row.Active)
            .Select(row => new { row.Fingerprint, row.ParametersJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var active = new List<(OpenTlsRejections.TlsKey, string)>(rows.Count);
        foreach (var row in rows)
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ParametersJson);
            if (parameters is not null && parameters.TryGetValue("subsystem", out var subsystem) && parameters.TryGetValue("host", out var host))
                active.Add((new OpenTlsRejections.TlsKey(subsystem, DnsHostName.Normalize(host)), row.Fingerprint));
        }

        open.Replace(active, readStartedAt);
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
                try
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "The open certificate rejection alerts could not be read from the table.");
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
