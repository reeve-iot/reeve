using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Security;

public sealed class EgressAlertClearService(
    OpenEgressAlerts open,
    IAlertRegistry alerts,
    IServiceScopeFactory scopeFactory,
    ILogger<EgressAlertClearService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RefreshLoopAsync(stoppingToken), ClearLoopAsync(stoppingToken));

    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var readStartedAt = OpenEgressAlerts.BeginRefresh();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.AlertRows.AsNoTracking()
            .Where(row => row.Kind == "egress.denied" && row.Active)
            .Select(row => row.ParametersJson)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var active = new List<OpenEgressAlerts.AlertKey>(rows.Count);
        foreach (var json in rows)
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (parameters is not null && OpenEgressAlerts.AlertKey.From(parameters) is { } key) active.Add(key);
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
                try
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "The open egress alerts could not be read from the table.");
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
