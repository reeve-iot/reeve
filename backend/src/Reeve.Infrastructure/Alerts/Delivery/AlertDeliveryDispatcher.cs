using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Alerts.Delivery;

public sealed partial class AlertDeliveryDispatcher(
    IAlertDeliveryOutbox outbox,
    IAlertDeliveryRecheck recheck,
    IAlertNotificationSinkResolver sinks,
    IFeatureConfig<HomeConfig> homeConfig,
    TimeProvider time,
    ILogger<AlertDeliveryDispatcher> logger)
{
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan NotRunningDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(5);

    public async Task DeliverAsync(IReadOnlyList<AlertDeliveryOutboxRow> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await DeliverAsync(row, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox row {RowId} could not be settled; its claim will expire.", row.Id);
            }
        }
    }

    private async Task DeliverAsync(AlertDeliveryOutboxRow row, CancellationToken ct)
    {
        var token = row.ClaimToken!.Value;
        var now = time.GetUtcNow();
        var skip = await recheck.RowsToSkipAsync([row], now, ct).ConfigureAwait(false);
        if (skip.Contains(row.Id))
        {
            await outbox.MarkSkippedAsync(row.Id, token, ct).ConfigureAwait(false);
            return;
        }

        if (now >= row.ExpiresAtUtc)
        {
            var error = row.LastError ?? "No replica ran the notification sink before the row expired.";
            LogExpired(logger, row.Id, row.SinkInstanceId, row.Attempts, error);
            await outbox.MarkFailedAsync(row.Id, token, error, ct).ConfigureAwait(false);
            return;
        }

        if (sinks.Resolve(row.SinkInstanceId) is not { } sink)
        {
            await outbox.RescheduleAsync(row.Id, token, NotRunningDelay, new SinkNotRunningException(row.SinkInstanceId), ct)
                .ConfigureAwait(false);
            return;
        }

        Guid? userId = row.UserNotificationId is { } notification
            ? await outbox.RecipientAsync(notification, ct).ConfigureAwait(false)
            : null;
        var message = userId is not null && now - row.CreatedAtUtc > LateAfter ? WithOriginalTime(row) : row.Message;
        if (await outbox.BeginAttemptAsync(row.Id, token, ct).ConfigureAwait(false) is not { } attempts) return;

        using var sendScope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sendScope.CancelAfter(SendTimeout);
        try
        {
            await sink.SendNotificationAsync(row.Title, message, row.Level, userId, sendScope.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (sendScope.IsCancellationRequested)
        {
            await RetryLaterAsync(row, attempts, new TimeoutException($"The sink did not answer within {SendTimeout.TotalSeconds:0} s."), ct)
                .ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            await RetryLaterAsync(row, attempts, exception, ct).ConfigureAwait(false);
            return;
        }

        await outbox.MarkSentAsync(row.Id, token, ct).ConfigureAwait(false);
    }

    private string WithOriginalTime(AlertDeliveryOutboxRow row)
    {
        var local = HomeZoneCalendar.WallClock(row.CreatedAtUtc, HomeZoneCalendar.Of(homeConfig, logger));
        return string.Create(CultureInfo.InvariantCulture, $"({local:HH:mm}) {row.Message}");
    }

    private async Task RetryLaterAsync(AlertDeliveryOutboxRow row, int attempts, Exception exception, CancellationToken ct)
    {
        LogDeliveryRetry(logger, exception, row.Id, row.SinkInstanceId, attempts);
        await outbox.RescheduleAsync(row.Id, row.ClaimToken!.Value, AlertDeliveryRetryPolicy.BackoffForAttempt(attempts), exception, ct)
            .ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox row {RowId} to sink {SinkId} failed on attempt {Attempts}; it will be retried.")]
    private static partial void LogDeliveryRetry(ILogger logger, Exception exception, long rowId, Guid sinkId, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox row {RowId} to sink {SinkId} expired after {Attempts} attempts: {LastError}")]
    private static partial void LogExpired(ILogger logger, long rowId, Guid sinkId, int attempts, string lastError);
}
