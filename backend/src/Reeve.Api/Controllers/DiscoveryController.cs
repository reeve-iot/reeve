using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Api.Controllers;

/// <summary>Discovery API — requires integrations.manage permission.</summary>
[ApiController]
[Route("api/discovery")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DiscoveryController(
    ReeveDbContext dbContext,
    IBackendCluster cluster,
    IAuditWriter auditWriter,
    ISystemClock systemClock,
    PluginRegistry pluginRegistry,
    [FromKeyedServices("core:discovery")] IObjectStorage discoveryStorage) : ReeveControllerBase
{
    /// <summary>Lists active discovered device candidates; 403 without integrations.manage.</summary>
    [HttpGet("candidates")]
    public async Task<ActionResult<IReadOnlyList<DiscoveryCandidateResponse>>> GetCandidates(
        [FromQuery] string? type = null,
        [FromQuery] bool dismissed = false,
        CancellationToken cancellationToken = default)
    {
        if (!HasDiscoveryPermission())
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "integrations.manage permission is required to list discovered candidates."));
        }

        var now = systemClock.UtcNow;
        var query = dbContext.DiscoveredCandidates
            .AsNoTracking()
            .Where(c => c.ExpiresAtUtc > now);

        if (!string.IsNullOrWhiteSpace(type))
        {
            query = query.Where(c => c.Type == type);
        }

        if (!dismissed)
        {
            query = query.Where(c => c.DismissedAtUtc == null);
        }

        var rawCandidates = await query
            .OrderByDescending(c => c.LastSeenUtc)
            .Select(c => new
            {
                c.Id,
                c.Type,
                c.Identifier,
                c.SuggestedPluginTypeId,
                c.FirstSeenUtc,
                c.LastSeenUtc,
                c.ExpiresAtUtc,
                c.DismissedAtUtc,
            })
            .ToListAsync(cancellationToken);

        var matcherIndex = pluginRegistry.MatcherIndex;

        var candidates = new List<DiscoveryCandidateResponse>(rawCandidates.Count);
        foreach (var c in rawCandidates)
        {
            var storageKey = DiscoveredCandidate.MetadataKey(c.Type, c.Identifier);
            var metadataBytes = await discoveryStorage.GetBytesAsync(storageKey, cancellationToken);
            var metadataJson = metadataBytes is null
                ? "{}"
                : Encoding.UTF8.GetString(metadataBytes);

            IReadOnlyDictionary<string, string>? resolvedPrefill = null;
            if (c.SuggestedPluginTypeId is not null)
            {
                var metadata = DeserializeMetadata(metadataJson);
                var matchResult = matcherIndex.MatchWithPrefill(new Reeve.PluginAbstractions.Discovery.DiscoveredCandidate(
                    c.Type, c.Identifier, c.SuggestedPluginTypeId, metadata));
                if (matchResult?.Prefill is { } prefillTemplate)
                {
                    resolvedPrefill = ResolvePrefill(prefillTemplate, metadata);
                }
            }

            candidates.Add(new DiscoveryCandidateResponse(
                c.Id,
                c.Type,
                c.Identifier,
                c.SuggestedPluginTypeId,
                metadataJson,
                c.FirstSeenUtc,
                c.LastSeenUtc,
                c.ExpiresAtUtc,
                c.DismissedAtUtc,
                resolvedPrefill));
        }

        return Ok(candidates);
    }

    /// <summary>Dismisses a candidate. Dismissed candidates stay until expiry, excluded from the
    /// default listing, so re-discovery does not re-surface them.</summary>
    [HttpPost("candidates/{id:guid}/dismiss")]
    public async Task<IActionResult> DismissCandidate(Guid id, CancellationToken cancellationToken)
    {
        if (!HasDiscoveryPermission())
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "integrations.manage permission is required."));
        }

        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }

        var candidate = await dbContext.DiscoveredCandidates.FindAsync([id], cancellationToken);
        if (candidate == null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, $"Candidate {id} not found."));
        }

        candidate.Dismiss(systemClock.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new ApplicationAuditEntry(
            userId,
            "discovery.candidate.dismissed",
            "discovery",
            id,
            new { type = candidate.Type, identifier = candidate.Identifier }),
            cancellationToken);

        return NoContent();
    }

    /// <summary>Runs a discovery scan and answers with its result, rate-limited to 5 per hour per user; 502 with the
    /// reason when the scan failed.</summary>
    [HttpPost("scan")]
    [EnableRateLimiting("discovery-scan")]
    public async Task<ActionResult<DiscoveryScanResponse>> TriggerScan(CancellationToken cancellationToken)
    {
        if (!HasDiscoveryPermission())
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "integrations.manage permission is required."));
        }

        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }

        var maintenance = cluster.Grains.GetGrain<IMaintenanceGrain>(0);

        await auditWriter.WriteAsync(new ApplicationAuditEntry(
            userId,
            "discovery.scan.triggered",
            "discovery"),
            cancellationToken);

        return await maintenance.RunNowAsync(DiscoveryScanStep.Name) switch
        {
            StepRun.Completed completed => Ok(new DiscoveryScanResponse(
                systemClock.UtcNow, DiscoveryScanSummary.Parse(completed.Detail).DevicesSeen)),
            StepRun.Failed failed => ScanFailed(failed.Error),
            _ => ScanFailed("The replica that runs the background work does not know the discovery scan. "
                + "Try again when every replica runs the same version."),
        };
    }

    private ObjectResult ScanFailed(string error) =>
        StatusCode(StatusCodes.Status502BadGateway, CreateProblem(StatusCodes.Status502BadGateway, error));

    private bool HasDiscoveryPermission()
    {
        return User.HasClaim(
            AuthenticationConstants.PermissionsClaim,
            PermissionCodes.IntegrationsManage);
    }

    private static Dictionary<string, string> ResolvePrefill(
        IReadOnlyDictionary<string, string> template,
        Dictionary<string, object?> metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, valueTemplate) in template)
        {
            const string prefix = "$candidate.metadata.";
            if (valueTemplate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var metadataKey = valueTemplate[prefix.Length..];
                if (metadata.TryGetValue(metadataKey, out var metadataValue) && metadataValue is not null)
                {
                    result[field] = metadataValue.ToString() ?? string.Empty;
                }
            }
            else
            {
                result[field] = valueTemplate;
            }
        }
        return result;
    }

    private static Dictionary<string, object?> DeserializeMetadata(string metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return new Dictionary<string, object?>();
        }

        try
        {
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(metadataJson);
            if (doc is null) return new Dictionary<string, object?>();

            return doc.ToDictionary(
                kv => kv.Key,
                kv => (object?)(kv.Value.ValueKind switch
                {
                    JsonValueKind.String => kv.Value.GetString(),
                    JsonValueKind.Number => kv.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => kv.Value.GetRawText(),
                }),
                StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }
}
