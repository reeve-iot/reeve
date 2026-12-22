using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertRow
{
    public Guid Id { get; set; }
    public string Fingerprint { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string ParametersJson { get; set; } = null!;
    public Guid? PluginInstanceId { get; set; }
    public IssueSeverity Severity { get; set; }
    public AlertLifecycle Lifecycle { get; set; }
    public string Message { get; set; } = null!;
    public string? FixHint { get; set; }
    public string? RepairFlowId { get; set; }
    public string? DocsUrl { get; set; }
    public string? MetadataJson { get; set; }
    public bool Active { get; set; }
    public AlertState State { get; set; }
    public int Occurrence { get; set; }
    public int OccurrenceCount { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset LastSeenAtUtc { get; set; }
    public DateTimeOffset? ResolvedAtUtc { get; set; }
    public int AttentionEpoch { get; set; }
    public DateTimeOffset AttentionSinceUtc { get; set; }
    public int? AcknowledgedOccurrence { get; set; }
    public IssueSeverity? AcknowledgedSeverity { get; set; }
    public int? DeliveredOccurrence { get; set; }
    public IssueSeverity? DeliveredSeverity { get; set; }
    public Guid? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAtUtc { get; set; }

    public string? SubjectDeviceId { get; set; }
    public string? SubjectAutomationId { get; set; }
}

public sealed class AlertDeliveryOutboxRow
{
    public long Id { get; set; }
    public Guid? AlertId { get; set; }
    public string? Fingerprint { get; set; }
    public int? Occurrence { get; set; }
    public IssueSeverity? Severity { get; set; }
    public long? UserNotificationId { get; set; }
    public Guid SinkInstanceId { get; set; }
    public string Title { get; set; } = null!;
    public string Message { get; set; } = null!;
    public string Level { get; set; } = null!;
    public string State { get; set; } = null!;
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAtUtc { get; set; }
    public Guid? ClaimToken { get; set; }
    public DateTimeOffset? ClaimedUntilUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string? LastError { get; set; }
}

public sealed class AlertSuppressionRow
{
    public string Fingerprint { get; set; } = null!;
    public AlertSuppressionMode Mode { get; set; }
    public IssueSeverity Severity { get; set; }
    public DateTimeOffset? UntilUtc { get; set; }
    public Guid? PluginInstanceId { get; set; }
    public Guid? SetBy { get; set; }
    public DateTimeOffset SetAtUtc { get; set; }
    public string? Note { get; set; }
}

public sealed class AlertUserStateRow
{
    public Guid UserId { get; set; }
    public DateTimeOffset? LastSignInAtUtc { get; set; }
    public DateTimeOffset? PreviousSignInAtUtc { get; set; }
}

public sealed class AlertUserDismissalRow
{
    public Guid UserId { get; set; }
    public Guid AlertId { get; set; }
    public int AttentionEpoch { get; set; }
}
