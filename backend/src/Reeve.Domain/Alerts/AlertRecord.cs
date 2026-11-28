using Reeve.Domain.Entities;

namespace Reeve.Domain.Alerts;

public enum AlertState { Open, Resolved }
public enum AlertSuppressionMode { Snoozed, Silenced }

public sealed record AlertPayload(string Message, string? FixHint, string? RepairFlowId, string? DocsUrl, string? MetadataJson);

public sealed record AlertRecord(
    Guid Id,
    string Fingerprint,
    string Kind,
    IReadOnlyDictionary<string, string> Parameters,
    Guid? PluginInstanceId,
    IssueSeverity Severity,
    AlertLifecycle Lifecycle,
    AlertPayload Payload,
    bool Active,
    AlertState State,
    int Occurrence,
    int OccurrenceCount,
    DateTimeOffset FirstSeenAtUtc,
    DateTimeOffset LastSeenAtUtc,
    DateTimeOffset? ResolvedAtUtc,
    int AttentionEpoch,
    DateTimeOffset AttentionSinceUtc,
    int? AcknowledgedOccurrence,
    IssueSeverity? AcknowledgedSeverity,
    Guid? AcknowledgedBy,
    DateTimeOffset? AcknowledgedAtUtc);

public sealed record AlertSuppression(
    string Fingerprint,
    AlertSuppressionMode Mode,
    IssueSeverity Severity,
    DateTimeOffset? UntilUtc,
    Guid? SetBy,
    DateTimeOffset SetAtUtc,
    string? Note,
    Guid? PluginInstanceId)
{
    public static bool Covers(IssueSeverity suppressionSeverity, AlertSuppressionMode mode, DateTimeOffset? untilUtc,
        IssueSeverity alertSeverity, DateTimeOffset now)
    {
        AlertRules.RequireUtc(now, nameof(now));
        if (untilUtc is { } until) AlertRules.RequireUtc(until, nameof(untilUtc));
        return alertSeverity <= suppressionSeverity && (mode == AlertSuppressionMode.Silenced || untilUtc > now);
    }
}
