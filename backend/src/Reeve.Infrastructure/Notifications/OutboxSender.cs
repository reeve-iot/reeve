using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;

namespace Reeve.Infrastructure.Notifications;

public sealed class OutboxSender(
    IServiceScopeFactory scopes,
    NotificationSinkCatalog sinks,
    OutboxKick kick,
    TimeProvider time,
    ILogger<OutboxSender> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);
    private readonly Dictionary<Guid, Task> sending = [];
    private DateTimeOffset nextPurge = DateTimeOffset.MinValue;

    internal Task Sending => Task.WhenAll(sending.Values);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var timer = time.CreateTimer(_ => kick.Kick(), null, Interval, Interval);
        try
        {
            while (true)
            {
                try { await RunOnceAsync(stoppingToken).ConfigureAwait(false); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Notification delivery pass failed.");
                }

                await kick.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Sending.ConfigureAwait(false); }
    }

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var finished in sending.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToList())
            sending.Remove(finished);

        var running = await sinks.RememberRunningAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IAlertDeliveryOutbox>();
        var claimed = await outbox.ClaimAsync(running, sending.Keys, cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var rows in claimed.GroupBy(row => row.SinkInstanceId))
            sending[rows.Key] = SendAsync([.. rows.OrderBy(row => row.Id)], cancellationToken);

        var now = time.GetUtcNow();
        if (now < nextPurge) return;
        await outbox.PurgeAsync(cancellationToken).ConfigureAwait(false);
        nextPurge = now + PurgeInterval;
    }

    private async Task SendAsync(IReadOnlyList<AlertDeliveryOutboxRow> rows, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AlertDeliveryDispatcher>()
                .DeliverAsync(rows, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Delivery to sink {SinkId} ended early; its claims will expire.", rows[0].SinkInstanceId);
        }
    }
}
