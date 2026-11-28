using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Alerts;

namespace Reeve.Application.Alerts;

public enum AlertSnoozeDuration { OneHour, OneDay, SevenDays }

public enum AlertActionStatus { Done, NotFound, Forbidden, NothingToRemove }

public static class AlertAuditActions
{
    public const string Acknowledged = "alerts.acknowledged";
    public const string Snoozed = "alerts.snoozed";
    public const string Unsnoozed = "alerts.unsnoozed";
    public const string Silenced = "alerts.silenced";
    public const string Unsilenced = "alerts.unsilenced";
}

public sealed class AlertActionService(IAlertQuery query, IAlertRegistry registry, IAuditWriter auditWriter, ISystemClock clock)
{
    public Task<AlertActionStatus> AcknowledgeAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default) =>
        ActAsync(viewer, alertId, AlertAuditActions.Acknowledged, null, (item, now, ct) => registry.AcknowledgeAsync(item.Alert.Fingerprint, viewer.UserId, now, ct), cancellationToken);

    public Task<AlertActionStatus> SnoozeAsync(AlertViewer viewer, Guid alertId, AlertSnoozeDuration duration, string? note, CancellationToken cancellationToken = default)
    {
        var span = ToTimeSpan(duration);
        return ActAsync(viewer, alertId, AlertAuditActions.Snoozed, new { hours = span.TotalHours, hasNote = note is not null },
            (item, now, ct) => registry.SnoozeAsync(item.Alert.Fingerprint, span, viewer.UserId, note, now, ct), cancellationToken);
    }

    public Task<AlertActionStatus> SilenceAsync(AlertViewer viewer, Guid alertId, string? note, CancellationToken cancellationToken = default) =>
        ActAsync(viewer, alertId, AlertAuditActions.Silenced, new { hasNote = note is not null },
            (item, now, ct) => registry.SilenceAsync(item.Alert.Fingerprint, viewer.UserId, note, now, ct), cancellationToken);

    public Task<AlertActionStatus> UnsnoozeAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default) =>
        ActAsync(viewer, alertId, AlertAuditActions.Unsnoozed, null,
            (item, now, ct) => registry.RemoveSuppressionAsync(item.Alert.Fingerprint, AlertSuppressionMode.Snoozed, now, ct), cancellationToken, AlertActionStatus.NothingToRemove);

    public Task<AlertActionStatus> UnsilenceAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default) =>
        ActAsync(viewer, alertId, AlertAuditActions.Unsilenced, null,
            (item, now, ct) => registry.RemoveSuppressionAsync(item.Alert.Fingerprint, AlertSuppressionMode.Silenced, now, ct), cancellationToken, AlertActionStatus.NothingToRemove);

    public static TimeSpan ToTimeSpan(AlertSnoozeDuration duration) => duration switch
    {
        AlertSnoozeDuration.OneHour => TimeSpan.FromHours(1),
        AlertSnoozeDuration.OneDay => TimeSpan.FromDays(1),
        AlertSnoozeDuration.SevenDays => TimeSpan.FromDays(7),
        _ => throw new ArgumentOutOfRangeException(nameof(duration))
    };

    private async Task<AlertActionStatus> ActAsync(AlertViewer viewer, Guid alertId, string auditAction, object? details,
        Func<AlertListItem, DateTimeOffset, CancellationToken, Task<bool>> write, CancellationToken cancellationToken,
        AlertActionStatus whenNothingChanged = AlertActionStatus.NotFound)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var item = await query.GetAsync(viewer, alertId, cancellationToken).ConfigureAwait(false);
        if (item is null) return AlertActionStatus.NotFound;
        if (!AlertAccess.MayAct(item.Alert.Kind, viewer.PermissionCodes)) return AlertActionStatus.Forbidden;

        if (!await write(item, clock.UtcNow, cancellationToken).ConfigureAwait(false)) return whenNothingChanged;

        await auditWriter.WriteAsync(new AuditEntry(viewer.UserId, auditAction, "Alert", item.Alert.Id,
            new { fingerprint = item.Alert.Fingerprint, kind = item.Alert.Kind, severity = item.Alert.Severity.ToString(), details }), CancellationToken.None).ConfigureAwait(false);
        return AlertActionStatus.Done;
    }
}
