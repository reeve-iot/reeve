using Reeve.Domain.Entities;

namespace Reeve.Domain.Alerts;

public sealed record AlertDeliveryMark(int Occurrence, IssueSeverity Severity);

public sealed record ContinuedAlert(AlertState State, int Occurrence, IssueSeverity Severity, AlertDeliveryMark? Delivered);

public static class AlertDelivery
{
    public static IssueSeverity? Candidate(AlertRecord? before, AlertRecord after, AlertDeliveryMark? mark,
        IReadOnlyCollection<AlertSuppression> suppressions, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(suppressions);
        AlertRules.RequireUtc(now, nameof(now));

        var edge = before is null || after.Occurrence > before.Occurrence || after.Severity > before.Severity;
        if (!edge || after.State != AlertState.Open || SuppressedAt(after.Severity, suppressions, now)) return null;
        if (mark is { } delivered && delivered.Occurrence == after.Occurrence && after.Severity <= delivered.Severity)
            return null;
        return after.Severity;
    }

    public static AlertDeliveryMark? Continuing(AlertRecord after, AlertDeliveryMark? mark, IEnumerable<ContinuedAlert> continued)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(continued);
        var carried = continued
            .Where(alert => alert.State == AlertState.Open && alert.Delivered is { } delivered && delivered.Occurrence == alert.Occurrence
                && alert.Severity >= delivered.Severity)
            .Select(alert => (IssueSeverity?)alert.Delivered!.Severity)
            .Max();
        if (carried is not { } severity) return mark;
        if (mark is { } own && own.Occurrence == after.Occurrence && own.Severity >= severity) return mark;
        return new AlertDeliveryMark(after.Occurrence, severity);
    }

    public static bool Admits(IssueSeverity min, int sinkCount, IssueSeverity severity) =>
        sinkCount > 0 && severity >= min;

    public static bool SuppressedAt(IssueSeverity severity, IReadOnlyCollection<AlertSuppression> suppressions,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(suppressions);
        AlertRules.RequireUtc(now, nameof(now));
        return suppressions.Any(suppression => AlertSuppression.Covers(
            suppression.Severity, suppression.Mode, suppression.UntilUtc, severity, now));
    }
}
