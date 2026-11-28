using Reeve.Domain.Entities;

namespace Reeve.Domain.Alerts;

public static class AlertRules
{
    public static bool AcknowledgementCovers(AlertRecord row) =>
        row.AcknowledgedOccurrence == row.Occurrence && row.AcknowledgedSeverity is { } level && row.Severity <= level;

    public static bool NeedsAttention(AlertRecord row, IEnumerable<AlertSuppression> suppressions, DateTimeOffset now)
    {
        RequireUtc(now, nameof(now));
        if (row.Severity < IssueSeverity.Warning || row.State != AlertState.Open) return false;
        if (suppressions.Any(s => string.Equals(s.Fingerprint, row.Fingerprint, StringComparison.Ordinal) &&
                                  AlertSuppression.Covers(s.Severity, s.Mode, s.UntilUtc, row.Severity, now))) return false;
        return !AcknowledgementCovers(row);
    }

    public static AlertRecord AdvanceAttentionEpoch(AlertRecord row, bool wasAttention, bool isAttention, DateTimeOffset now)
    {
        RequireUtc(now, nameof(now));
        return !wasAttention && isAttention
            ? row with { AttentionEpoch = row.AttentionEpoch + 1, AttentionSinceUtc = now }
            : row;
    }

    public static bool VisiblyChanged(AlertRecord? before, AlertRecord after) =>
        before is null || before with { LastSeenAtUtc = after.LastSeenAtUtc, Parameters = after.Parameters } != after;

    public static bool ShouldPurge(bool active, DateTimeOffset lastSeenAtUtc, DateTimeOffset now, TimeSpan retention)
    {
        RequireUtc(lastSeenAtUtc, nameof(lastSeenAtUtc));
        RequireUtc(now, nameof(now));
        if (retention <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention));
        return !active && lastSeenAtUtc < now - retention;
    }

    internal static void RequireUtc(DateTimeOffset value, string parameterName)
    {
        if (value.Offset != TimeSpan.Zero) throw new ArgumentException("Timestamp must be UTC.", parameterName);
    }
}
