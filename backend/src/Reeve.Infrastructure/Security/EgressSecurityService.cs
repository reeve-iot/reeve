using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.Security;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginPackaging.Hosts;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Security;

public sealed class EgressSecurityService(
    ReeveDbContext dbContext,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    IFeatureConfig<EgressAllowlistSnapshot> egressConfig,
    ISystemClock clock,
    ILogger<EgressSecurityService> logger) : IEgressSecurityService
{
    private const string EgressAuditEntity = "egress";

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IAuthorizationService authorizationService = authorizationService;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly IFeatureConfig<EgressAllowlistSnapshot> egressConfig = egressConfig;
    private readonly ISystemClock clock = clock;
    private readonly ILogger<EgressSecurityService> logger = logger;

    public async Task<IReadOnlyList<EgressAllowlistEntryResponse>> GetAllowlistAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressView, cancellationToken);

        if (egressConfig.IsManaged)
            return (egressConfig.TryGet()?.ConfiguredEntries ?? []).Select(ConfigResponse).ToList();

        var dbRows = await dbContext.EgressAllowlistEntries
            .OrderByDescending(e => e.CreatedAtUtc)
            .ToListAsync(cancellationToken);
        return dbRows.Select(DbResponse).ToList();
    }

    public async Task<IReadOnlyList<EgressAllowlistEntryResponse>> AddAllowlistAsync(Guid actorUserId, CreateEgressAllowlistRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressManage, cancellationToken);
        egressConfig.EnsureWritable();

        if (request.Entries is null || request.Entries.Count == 0)
            throw new ArgumentException("At least one entry is required.");

        var inputs = request.Entries.Select(ParseInput).ToList();

        var seen = (await dbContext.EgressAllowlistEntries
                .Select(e => new { e.Kind, e.Pattern })
                .ToListAsync(cancellationToken))
            .Select(e => (e.Kind, e.Pattern.ToLowerInvariant()))
            .ToHashSet();

        var now = clock.UtcNow;
        var added = new List<EgressAllowlistEntry>();
        foreach (var (kind, pattern, note) in inputs)
        {
            if (!seen.Add((kind, pattern.ToLowerInvariant())))
                continue;

            var entity = new EgressAllowlistEntry(Guid.NewGuid(), kind, pattern, true, note, actorUserId, now, now);
            dbContext.EgressAllowlistEntries.Add(entity);
            added.Add(entity);
        }

        if (added.Count > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            foreach (var e in added)
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "egress.allowlist.added", EgressAuditEntity, e.Id, new { Kind = e.Kind.ToString(), e.Pattern }),
                    cancellationToken);
        }

        return added.Select(DbResponse).ToList();
    }

    private static (EgressAllowlistEntryKind Kind, string Pattern, string? Note) ParseInput(EgressAllowlistEntryInput input)
    {
        if (!Enum.TryParse<EgressAllowlistEntryKind>(input.Kind, ignoreCase: true, out var kind))
            throw new ArgumentException($"Unknown egress allowlist kind '{input.Kind}'.");

        var pattern = (input.Pattern ?? string.Empty).Trim();
        if (!ManagedEgress.IsValidPattern(kind, pattern))
            throw new ArgumentException(kind == EgressAllowlistEntryKind.IpAddress
                ? $"Invalid pattern '{input.Pattern}' for kind {kind}: expected an exact IP address."
                : $"Invalid pattern '{input.Pattern}' for kind {kind}: expected {SsrfHostPattern.Rule}.");

        return (kind, pattern, string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim());
    }

    public async Task<EgressAllowlistEntryResponse> UpdateAllowlistEntryAsync(Guid actorUserId, Guid id, UpdateEgressAllowlistEntryRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressManage, cancellationToken);
        egressConfig.EnsureWritable();

        var entity = await dbContext.EgressAllowlistEntries.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entity is null)
            throw new EgressAllowlistEntryNotFoundException(id);

        var now = clock.UtcNow;
        entity.SetEnabled(request.Enabled ?? entity.Enabled, now);
        if (request.Note is not null)
            entity.SetNote(request.Note, now);

        await dbContext.SaveChangesAsync(cancellationToken);
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "egress.allowlist.toggled", EgressAuditEntity, entity.Id, new { entity.Enabled, entity.Note }),
            cancellationToken);

        return DbResponse(entity);
    }

    public async Task<DeleteEgressResult> DeleteAllowlistEntryAsync(Guid actorUserId, Guid id, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressManage, cancellationToken);
        egressConfig.EnsureWritable();

        var entity = await dbContext.EgressAllowlistEntries.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entity is not null)
        {
            dbContext.EgressAllowlistEntries.Remove(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "egress.allowlist.removed", EgressAuditEntity, entity.Id, new { Kind = entity.Kind.ToString(), entity.Pattern }),
                cancellationToken);
            return DeleteEgressResult.Deleted;
        }

        return DeleteEgressResult.NotFound;
    }

    public async Task<UnblockEgressResult> UnblockAsync(Guid actorUserId, UnblockEgressRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressManage, cancellationToken);
        egressConfig.EnsureWritable();

        var evt = await dbContext.BlockedEgressEvents.FirstOrDefaultAsync(e => e.Id == request.BlockedEgressEventId, cancellationToken);
        if (evt is null)
            return new UnblockEgressResult(UnblockOutcome.EventNotFound, null, null, null, "Blocked egress event not found.");

        if (string.Equals(evt.Reason, "PluginHostNotAllowlisted", StringComparison.Ordinal))
            return new UnblockEgressResult(UnblockOutcome.PluginGrantRequired, null, evt.PluginTypeId, evt.PluginInstanceId,
                "This egress was blocked by a plugin host allowlist. Grant the host to the plugin, not the operator allowlist.");

        if (evt.Reason is "NonHttpScheme" or "EmbeddedCredentials" or "DnsUnresolvable" or "NotAbsoluteUri")
            return new UnblockEgressResult(UnblockOutcome.NotFixable, null, null, null,
                $"Egress blocked for reason '{evt.Reason}' cannot be resolved by allowlisting a host.");

        EgressAllowlistEntryKind kind;
        var elevated = false;
        if (string.Equals(evt.Reason, "HostNotAllowlisted", StringComparison.Ordinal))
        {
            kind = EgressAllowlistEntryKind.Host;
        }
        else if (string.Equals(evt.Reason, "BlockedPrivateIp", StringComparison.Ordinal))
        {
            elevated = true;
            kind = IPAddress.TryParse(evt.Host, out _) ? EgressAllowlistEntryKind.IpAddress : EgressAllowlistEntryKind.PrivateHost;
        }
        else
        {
            return new UnblockEgressResult(UnblockOutcome.NotFixable, null, null, null,
                $"Egress blocked for reason '{evt.Reason}' cannot be resolved by allowlisting a host.");
        }

        var pattern = evt.Host;
        if (!ManagedEgress.IsValidPattern(kind, pattern))
            return new UnblockEgressResult(UnblockOutcome.NotFixable, null, null, null,
                $"Blocked host '{evt.Host}' is not a valid {kind} allowlist pattern.");

        var now = clock.UtcNow;
        var normalizedPattern = pattern.ToLowerInvariant();
        var entity = await dbContext.EgressAllowlistEntries.FirstOrDefaultAsync(
            e => e.Kind == kind && e.Pattern.ToLower() == normalizedPattern, cancellationToken);
        if (entity is null)
        {
            entity = new EgressAllowlistEntry(Guid.NewGuid(), kind, pattern, true, $"Unblocked from event {evt.Id}", actorUserId, now, now);
            dbContext.EgressAllowlistEntries.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        else if (!entity.Enabled)
        {
            entity.SetEnabled(true, now);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "egress.allowlist.unblocked", EgressAuditEntity, entity.Id,
                new { kind = kind.ToString(), pattern, evt.Reason, elevated, sourceBlockedEventId = evt.Id }),
            cancellationToken);
        if (elevated)
            logger.LogWarning(
                "egress.allowlist.unblocked.elevated: user {UserId} unblocked private/IP egress target {Kind}:{Pattern} (event {EventId}).",
                actorUserId, kind, pattern, evt.Id);

        return new UnblockEgressResult(UnblockOutcome.Created, DbResponse(entity), null, null, null);
    }

    public async Task<PaginatedBlockedEgressResponse> GetBlockedAsync(Guid actorUserId, BlockedEgressFilter filter, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressView, cancellationToken);

        var query = ApplyBlockedFilter(dbContext.BlockedEgressEvents.AsQueryable(), filter);
        var totalCount = await query.CountAsync(cancellationToken);

        var (page, pageSize) = Paging.ClampPage(filter.Page, filter.PageSize, 1000);

        var entries = await query
            .OrderByDescending(e => e.LastSeenUtc)
            .ThenByDescending(e => e.Id)
            .ApplyPage(page, pageSize, 1000)
            .Select(e => new BlockedEgressEntryResponse(
                e.Id, e.Host, e.Port, e.Scheme, e.ResolvedIp, e.Reason, e.Subsystem,
                e.PluginTypeId, e.PluginInstanceId, e.WorkflowExecutionId, e.ActorUserId,
                e.FirstSeenUtc, e.LastSeenUtc, e.OccurrenceCount))
            .ToListAsync(cancellationToken);

        return new PaginatedBlockedEgressResponse(entries, page, pageSize, totalCount);
    }

    public async Task ExportBlockedAsCsvAsync(Guid actorUserId, BlockedEgressFilter filter, Func<Stream> onAuthorized, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.EgressView, cancellationToken);

        var outputStream = onAuthorized();
        await using var writer = new StreamWriter(outputStream, leaveOpen: true);
        await writer.WriteLineAsync("Id,Host,Port,Scheme,ResolvedIp,Reason,Subsystem,PluginTypeId,PluginInstanceId,WorkflowExecutionId,ActorUserId,FirstSeenUtc,LastSeenUtc,OccurrenceCount".AsMemory(), cancellationToken);

        var rows = await ApplyBlockedFilter(dbContext.BlockedEgressEvents.AsQueryable(), filter)
            .OrderByDescending(e => e.LastSeenUtc)
            .ThenByDescending(e => e.Id)
            .Take(100_000)
            .ToListAsync(cancellationToken);

        foreach (var e in rows)
        {
            await writer.WriteLineAsync(FormatCsvLine(
                e.Id.ToString(), e.Host, e.Port?.ToString(), e.Scheme, e.ResolvedIp, e.Reason, e.Subsystem,
                e.PluginTypeId, e.PluginInstanceId?.ToString(), e.WorkflowExecutionId?.ToString(),
                e.ActorUserId?.ToString(), e.FirstSeenUtc.ToString("O"), e.LastSeenUtc.ToString("O"),
                e.OccurrenceCount.ToString()).AsMemory(), cancellationToken);
        }
        await writer.FlushAsync(cancellationToken);
    }

    private static IQueryable<BlockedEgressEvent> ApplyBlockedFilter(IQueryable<BlockedEgressEvent> query, BlockedEgressFilter filter)
    {
        if (!string.IsNullOrWhiteSpace(filter.Host))
            query = query.Where(e => e.Host == filter.Host);
        if (!string.IsNullOrWhiteSpace(filter.Reason))
            query = query.Where(e => e.Reason == filter.Reason);
        if (!string.IsNullOrWhiteSpace(filter.Subsystem))
            query = query.Where(e => e.Subsystem == filter.Subsystem);
        if (filter.FromUtc.HasValue)
            query = query.Where(e => e.LastSeenUtc >= filter.FromUtc.Value);
        if (filter.ToUtc.HasValue)
            query = query.Where(e => e.FirstSeenUtc <= filter.ToUtc.Value);
        return query;
    }

    private static string FormatCsvLine(params string?[] fields)
        => string.Join(",", fields.Select(CsvField.Neutralize));

    private static EgressAllowlistEntryResponse ConfigResponse(ConfiguredEgressEntry entry)
        => new(ConfigEntryId(entry.Kind, entry.Pattern), entry.Kind.ToString(), entry.Pattern, true, entry.Note, "config", null, default);

    private static EgressAllowlistEntryResponse DbResponse(EgressAllowlistEntry e)
        => new(e.Id, e.Kind.ToString(), e.Pattern, e.Enabled, e.Note, "db", e.CreatedByUserId, e.CreatedAtUtc);

    private static readonly Guid ConfigEntryNamespace = Guid.Parse("3b7e5a14-62c9-4d08-9f3a-8e1d0c4b7a26");

    private static Guid ConfigEntryId(EgressAllowlistEntryKind kind, string pattern) =>
        ManagedIndexIdentity.NameBasedV8(ConfigEntryNamespace, $"config|{kind}|{pattern}");
}
