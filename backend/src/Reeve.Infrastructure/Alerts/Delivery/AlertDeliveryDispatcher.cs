using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Alerts.Delivery;

public sealed partial class AlertDeliveryDispatcher(
    IAlertDeliveryOutbox outbox,
    IAlertDeliveryRecheck recheck,
    IAlertNotificationSinkResolver sinks,
    ILogger<AlertDeliveryDispatcher> logger)
{
    internal const int BatchSize = 20;
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    public Task<int> PurgeAsync(CancellationToken cancellationToken) => outbox.PurgeCompletedAsync(cancellationToken);

    public async Task<int> RunOnceAsync(DateTimeOffset now, OwnedContext owner, CancellationToken cancellationToken)
    {
        var claimed = await outbox.ClaimAsync(BatchSize, cancellationToken).ConfigureAwait(false);
        if (claimed.Count == 0) return 0;
        foreach (var row in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await DeliverAsync(row, now, owner, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OwnershipLostException) { throw; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Alert delivery row {RowId} could not be settled; its claim will expire.", row.Id);
            }
        }

        return claimed.Count;
    }

    private async Task DeliverAsync(AlertDeliveryOutboxRow row, DateTimeOffset now, OwnedContext owner, CancellationToken ct)
    {
        var token = row.ClaimToken!.Value;
        var skip = await recheck.RowsToSkipAsync([row], now, ct).ConfigureAwait(false);
        if (skip.Contains(row.Id))
        {
            await outbox.MarkSkippedAsync(row.Id, token, ct).ConfigureAwait(false);
            return;
        }

        if (await outbox.BeginAttemptAsync(row.Id, token, ct).ConfigureAwait(false) is not { } attempts) return;
        var sink = sinks.Resolve(row.SinkInstanceId);
        if (sink is null)
        {
            await FailAttemptAsync(row, attempts, new SinkNotRunningException(row.SinkInstanceId), ct).ConfigureAwait(false);
            return;
        }

        owner.EnsureOwner();
        using var sendScope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sendScope.CancelAfter(SendTimeout);
        try
        {
            await sink.SendNotificationAsync(row.Title, row.Message, row.Level, null, sendScope.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (sendScope.IsCancellationRequested)
        {
            await FailAttemptAsync(row, attempts, new TimeoutException($"The sink did not answer within {SendTimeout.TotalSeconds:0} s."), ct)
                .ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            await FailAttemptAsync(row, attempts, exception, ct).ConfigureAwait(false);
            return;
        }

        await outbox.MarkSentAsync(row.Id, token, ct).ConfigureAwait(false);
    }

    private async Task FailAttemptAsync(AlertDeliveryOutboxRow row, int attempts, Exception exception, CancellationToken ct)
    {
        var token = row.ClaimToken!.Value;
        if (AlertDeliveryRetryPolicy.ShouldFail(attempts))
        {
            logger.LogWarning(exception, "Alert delivery row {RowId} to sink {SinkId} failed after {Attempts} attempts.",
                row.Id, row.SinkInstanceId, attempts);
            await outbox.MarkFailedAsync(row.Id, token, exception, ct).ConfigureAwait(false);
            return;
        }

        LogDeliveryRetry(logger, exception, row.Id, row.SinkInstanceId, attempts);
        await outbox.RescheduleAsync(row.Id, token, attempts, ct).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Alert delivery row {RowId} to sink {SinkId} failed on attempt {Attempts}; it will be retried.")]
    private static partial void LogDeliveryRetry(ILogger logger, Exception exception, long rowId, Guid sinkId, int attempts);
}
