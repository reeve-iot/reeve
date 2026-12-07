using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>One snooze or silence on an alert. It covers <see cref="Severity"/> and every level below it.</summary>
public sealed record AlertSuppressionDto(string Mode, string Severity, DateTimeOffset? UntilUtc, DateTimeOffset SetAtUtc, Guid? SetBy, string? Note);

/// <summary>An alert as the caller may see it. <see cref="NeedsAttention"/> is the server's verdict and is what
/// every count is made of.</summary>
public sealed record AlertDto(
    Guid Id,
    string Kind,
    string Box,
    string Lifecycle,
    string Severity,
    string State,
    bool Active,
    string Message,
    string? FixHint,
    string? RepairFlowId,
    string? DocsPath,
    string? DocsUrl,
    string? FixRoute,
    IReadOnlyDictionary<string, string> Parameters,
    Guid? PluginInstanceId,
    int Occurrence,
    int OccurrenceCount,
    DateTimeOffset FirstSeenAtUtc,
    DateTimeOffset LastSeenAtUtc,
    DateTimeOffset? ResolvedAtUtc,
    int AttentionEpoch,
    DateTimeOffset AttentionSinceUtc,
    bool NeedsAttention,
    bool Suppressed,
    bool Acknowledged,
    Guid? AcknowledgedBy,
    DateTimeOffset? AcknowledgedAtUtc,
    IReadOnlyList<AlertSuppressionDto> Suppressions,
    bool CanAct,
    string? MetadataJson);

/// <summary>Response body for <c>GET /api/alerts</c>. Every count covers everything the caller may see that
/// matches the filters, not only the returned page; <see cref="CriticalCount"/> is the part of <see cref="Total"/>
/// at Critical severity.</summary>
public sealed record AlertListResponse(IReadOnlyList<AlertDto> Items, int Total, int AttentionCount, int CriticalCount);

/// <summary>Request body for <c>POST /api/alerts/{id}/snooze</c>. <see cref="Duration"/> is <c>1h</c>, <c>1d</c> or <c>7d</c>.</summary>
public sealed record AlertSnoozeRequest(
    [Required] [StringLength(8)] string Duration,
    [StringLength(1000)] [NoControlCharacters] string? Note = null);

/// <summary>Request body for <c>POST /api/alerts/{id}/silence</c>.</summary>
public sealed record AlertSilenceRequest([StringLength(1000)] [NoControlCharacters] string? Note = null);

/// <summary>Payload of the <c>AlertsChanged</c> push. It names the alert and nothing else: a client refetches its
/// own filtered view.</summary>
public sealed record AlertsChangedEvent(Guid AlertId);

public sealed record AlertDeliverySettingsDto(string MinSeverity, IReadOnlyList<Guid> SinkInstanceIds);

/// <summary>A selectable or selected notification sink. A selected id whose plugin instance no longer exists comes back
/// with <c>Removed</c> set and its id as the display name, so the operator can untick it.</summary>
public sealed record AlertDeliverySinkDto(Guid Id, string DisplayName, bool Running, bool Removed);

public sealed record AlertDeliveryResponse(
    AlertDeliverySettingsDto Settings,
    IReadOnlyList<AlertDeliverySinkDto> AvailableSinks,
    DateTimeOffset? LastFailureAtUtc);
