using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Api.Controllers;

/// <summary>Discovery API — requires integrations.manage permission.</summary>
[ApiController]
[Route("api/discovery")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DiscoveryController(
    IBackendCluster cluster,
    IAuditWriter auditWriter,
    ISystemClock systemClock,
    PluginRegistry pluginRegistry) : ReeveControllerBase
{
    private IDiscoveryCandidatesGrain Candidates => cluster.Grains.GetGrain<IDiscoveryCandidatesGrain>(0);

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

        var held = await Candidates.ListAsync();
        var shown = held.Where(candidate =>
            (string.IsNullOrWhiteSpace(type) || candidate.Type == type) && (dismissed || candidate.DismissedAtUtc is null));
        var matcherIndex = pluginRegistry.MatcherIndex;

        var candidates = new List<DiscoveryCandidateResponse>(held.Length);
        foreach (var c in shown)
        {
            IReadOnlyDictionary<string, string>? resolvedPrefill = null;
            if (c.SuggestedPluginTypeId is not null)
            {
                var metadata = DeserializeMetadata(c.MetadataJson);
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
                c.MetadataJson,
                c.FirstSeenUtc,
                c.LastSeenUtc,
                c.ExpiresAtUtc,
                c.DismissedAtUtc,
                resolvedPrefill));
        }

        return Ok(candidates);
    }

    /// <summary>Dismisses a candidate. A dismissed candidate is left out of the default listing until it has
    /// not been seen for a day after its expiry.</summary>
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

        var candidate = await Candidates.DismissAsync(id);
        if (candidate is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, $"Candidate {id} not found."));
        }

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
