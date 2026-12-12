using Reeve.Domain.Entities;

namespace Reeve.Domain.Alerts;

public static class AlertTransition
{
    public static AlertRecord Raise(AlertKindDefinition kind, AlertFingerprint fingerprint, AlertRecord? current, Guid newRowId,
        IssueSeverity severity, AlertPayload payload, int countDelta, DateTimeOffset now, IReadOnlyCollection<AlertSuppression> suppressions)
    {
        ValidateRaise(kind, fingerprint, severity, payload, countDelta, now, suppressions);

        var eventDelta = kind.Lifecycle == AlertLifecycle.Event ? countDelta : 1;
        if (current is null)
        {
            if (newRowId == Guid.Empty) throw new ArgumentException("A new row needs an id.", nameof(newRowId));
            return new AlertRecord(newRowId, fingerprint.Hash, kind.Code, fingerprint.Parameters, fingerprint.PluginInstanceId, severity,
                kind.Lifecycle, payload, true, AlertState.Open, 1, eventDelta, now, now, null, 1, now, null, null, null, null);
        }

        if (!string.Equals(current.Fingerprint, fingerprint.Hash, StringComparison.Ordinal))
            throw new ArgumentException("Alert fingerprint cannot change.", nameof(fingerprint));

        var wasAttention = AlertRules.NeedsAttention(current, suppressions, now);
        var reopened = current.State == AlertState.Resolved;
        var count = kind.Lifecycle == AlertLifecycle.Event ? current.OccurrenceCount + countDelta : current.OccurrenceCount + (reopened ? 1 : 0);
        var next = current with
        {
            Lifecycle = kind.Lifecycle,
            State = AlertState.Open,
            Active = true,
            Severity = severity,
            Payload = payload,
            Occurrence = reopened ? current.Occurrence + 1 : current.Occurrence,
            OccurrenceCount = count,
            LastSeenAtUtc = now,
            ResolvedAtUtc = null,
            AcknowledgedOccurrence = reopened ? null : current.AcknowledgedOccurrence,
            AcknowledgedSeverity = reopened ? null : current.AcknowledgedSeverity,
            AcknowledgedBy = reopened ? null : current.AcknowledgedBy,
            AcknowledgedAtUtc = reopened ? null : current.AcknowledgedAtUtc
        };
        return AlertRules.AdvanceAttentionEpoch(next, wasAttention, AlertRules.NeedsAttention(next, suppressions, now), now);
    }

    private static void ValidateRaise(AlertKindDefinition kind, AlertFingerprint fingerprint, IssueSeverity severity,
        AlertPayload payload, int countDelta, DateTimeOffset now, IReadOnlyCollection<AlertSuppression> suppressions)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(suppressions);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload.Message);
        AlertRules.RequireUtc(now, nameof(now));
        ArgumentOutOfRangeException.ThrowIfLessThan(countDelta, 1);
        if (!string.Equals(fingerprint.Kind, kind.Code, StringComparison.Ordinal))
            throw new ArgumentException("Fingerprint belongs to another alert kind.", nameof(fingerprint));
        if (kind.Severity is { } fixedSeverity && fixedSeverity != severity)
            throw new ArgumentException($"Alert kind '{kind.Code}' has a fixed severity.", nameof(severity));
    }

    public static bool RaiseApplies(AlertRecord? current, bool onlyWhileOpen) => !onlyWhileOpen || current is { State: AlertState.Open };

    public static AlertRecord Clear(AlertRecord current, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null)
    {
        AlertRules.RequireUtc(now, nameof(now));
        if (current.State == AlertState.Resolved || WasSeenAfter(current, unlessSeenAfter)) return current;
        var lifecycle = LifecycleOf(current);
        if (lifecycle == AlertLifecycle.Condition || AlertRules.AcknowledgementCovers(current))
            return current with { Lifecycle = lifecycle, State = AlertState.Resolved, Active = false, ResolvedAtUtc = now };
        return current with { Lifecycle = lifecycle, Active = false, ResolvedAtUtc = null };
    }

    public static AlertLifecycle LifecycleOf(AlertRecord current) =>
        AlertKindCatalog.All.TryGetValue(current.Kind, out var kind) ? kind.Lifecycle : current.Lifecycle;

    public static bool WasSeenAfter(AlertRecord current, DateTimeOffset? time) =>
        time is { } limit && current.LastSeenAtUtc > limit;

    public static AlertRecord Acknowledge(AlertRecord current, Guid acknowledgedBy, DateTimeOffset now)
    {
        AlertRules.RequireUtc(now, nameof(now));
        if (current.State == AlertState.Resolved) return current;
        var lifecycle = LifecycleOf(current);
        var acknowledged = current with
        {
            Lifecycle = lifecycle,
            AcknowledgedOccurrence = current.Occurrence,
            AcknowledgedSeverity = current.Severity,
            AcknowledgedBy = acknowledgedBy,
            AcknowledgedAtUtc = now
        };
        return lifecycle == AlertLifecycle.Event && !current.Active
            ? acknowledged with { State = AlertState.Resolved, ResolvedAtUtc = now }
            : acknowledged;
    }

    public static AlertSuppression Snooze(AlertRecord alert, TimeSpan duration, AlertSuppression? existing, Guid? setBy, string? note, DateTimeOffset now)
    {
        AlertRules.RequireUtc(now, nameof(now));
        if (duration != TimeSpan.FromHours(1) && duration != TimeSpan.FromDays(1) && duration != TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(duration));
        RequireSameAlert(alert, existing);
        var live = existing is { UntilUtc: { } until } && until > now ? existing : null;
        return NewSuppression(alert, AlertSuppressionMode.Snoozed, live, now + duration, setBy, note, now);
    }

    public static AlertSuppression Silence(AlertRecord alert, AlertSuppression? existing, Guid? setBy, string? note, DateTimeOffset now)
    {
        AlertRules.RequireUtc(now, nameof(now));
        RequireSameAlert(alert, existing);
        return NewSuppression(alert, AlertSuppressionMode.Silenced, existing, null, setBy, note, now);
    }

    public static AlertRecord ApplySuppressionChange(AlertRecord alert, IReadOnlyCollection<AlertSuppression> before,
        IReadOnlyCollection<AlertSuppression> after, DateTimeOffset now)
    {
        var hadAttention = AlertRules.NeedsAttention(alert, before, now);
        var hasAttention = AlertRules.NeedsAttention(alert, after, now);
        return AlertRules.AdvanceAttentionEpoch(alert, hadAttention, hasAttention, now);
    }

    public static AlertRecord SnoozeExpired(AlertRecord alert, AlertSuppression expired,
        IReadOnlyCollection<AlertSuppression> remaining, DateTimeOffset now)
    {
        AlertRules.RequireUtc(now, nameof(now));
        if (expired.Mode != AlertSuppressionMode.Snoozed || expired.UntilUtc is not { } until || until > now)
            throw new ArgumentException("Only an expired snooze can be processed.", nameof(expired));
        if (!string.Equals(expired.Fingerprint, alert.Fingerprint, StringComparison.Ordinal))
            throw new ArgumentException("Snooze belongs to another alert.", nameof(expired));
        var wasAttention = AlertRules.NeedsAttention(alert, remaining.Append(expired).ToList(), until.AddTicks(-1));
        return AlertRules.AdvanceAttentionEpoch(alert, wasAttention, AlertRules.NeedsAttention(alert, remaining, now), now);
    }

    private static AlertSuppression NewSuppression(AlertRecord alert, AlertSuppressionMode mode, AlertSuppression? existing,
        DateTimeOffset? untilUtc, Guid? setBy, string? note, DateTimeOffset now)
    {
        var level = existing is not null && existing.Mode == mode && existing.Severity > alert.Severity ? existing.Severity : alert.Severity;
        return new AlertSuppression(alert.Fingerprint, mode, level, untilUtc, setBy, now, note, alert.PluginInstanceId);
    }

    private static void RequireSameAlert(AlertRecord alert, AlertSuppression? existing)
    {
        if (existing is not null && !string.Equals(existing.Fingerprint, alert.Fingerprint, StringComparison.Ordinal))
            throw new ArgumentException("Suppression belongs to another alert.", nameof(existing));
    }
}
