using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>A single allowlist row. Source is "config" (read-only, from SsrfGuardOptions) or "db".</summary>
public sealed record EgressAllowlistEntryResponse(
    Guid Id,
    string Kind,
    string Pattern,
    bool Enabled,
    string? Note,
    string Source,
    Guid? CreatedByUserId,
    DateTimeOffset CreatedAtUtc);

public sealed record EgressAllowlistEntryInput(
    [StringLength(64)] string Kind,
    [StringLength(512)] string Pattern,
    [StringLength(1000)] string? Note);

public sealed record CreateEgressAllowlistRequest(
    IReadOnlyList<EgressAllowlistEntryInput> Entries);

public sealed record UpdateEgressAllowlistEntryRequest(
    bool? Enabled,
    [StringLength(1000)] string? Note);

public sealed record UnblockEgressRequest(
    Guid BlockedEgressEventId);

public sealed record BlockedEgressFilter(
    string? Host = null,
    string? Reason = null,
    string? Subsystem = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Page = 1,
    int PageSize = 50);

/// <summary>All BlockedEgressEvent fields (Reason is a string superset of SsrfBlockReason).</summary>
public sealed record BlockedEgressEntryResponse(
    Guid Id,
    string Host,
    int? Port,
    string? Scheme,
    string? ResolvedIp,
    string Reason,
    string Subsystem,
    string? PluginTypeId,
    Guid? PluginInstanceId,
    Guid? WorkflowExecutionId,
    Guid? ActorUserId,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    int OccurrenceCount);

public sealed record PaginatedBlockedEgressResponse(
    IReadOnlyCollection<BlockedEgressEntryResponse> Entries,
    int Page,
    int PageSize,
    int TotalCount);
