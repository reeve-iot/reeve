using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Workloads;

namespace Reeve.Api.Controllers;

/// <summary>Self-scoped sidecar→backend REST surface, gated on the workload-rest token type. The target
/// instance id comes only from the principal's claim (never a caller-supplied id); access also requires the instance's consented callsBackendRest capability (403, not 401, when absent).</summary>
[ApiController]
[Route("api/workloads/self")]
[Authorize(
    AuthenticationSchemes = WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
    Policy = WorkloadRestAuthenticationDefaults.WorkloadRestSelfPolicy)]
public sealed class WorkloadSelfController(
    IWorkloadSelfConfigService selfConfigService,
    IWorkloadSelfDiscoveryIngestService discoveryIngestService) : ReeveControllerBase
{
    private const int MaxIngestBatchSize = 1000;

    private readonly IWorkloadSelfConfigService selfConfigService = selfConfigService;
    private readonly IWorkloadSelfDiscoveryIngestService discoveryIngestService = discoveryIngestService;

    /// <summary>Returns the caller instance's own resolved bootstrap/config. Self-scoped by the principal's
    /// claim; non-consented ⇒ 403, unknown/terminating instance ⇒ 404.</summary>
    [HttpGet]
    [ProducesResponseType<WorkloadSelfResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadSelfResponse>> GetSelf(CancellationToken cancellationToken)
    {
        if (!TryGetSelfInstanceId(out var instanceId))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                CreateProblem(
                    StatusCodes.Status403Forbidden,
                    "This endpoint is scoped to a workload instance and requires a workload-rest principal."));
        }

        var result = await selfConfigService.GetSelfAsync(instanceId, cancellationToken);

        return result.Outcome switch
        {
            WorkloadSelfConfigOutcome.Success => Ok(result.Response),

            WorkloadSelfConfigOutcome.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workload instance not found.")),

            WorkloadSelfConfigOutcome.NotConsented => StatusCode(
                StatusCodes.Status403Forbidden,
                CreateProblem(
                    StatusCodes.Status403Forbidden,
                    "This workload instance has not consented to the callsBackendRest privilege.")),

            _ => StatusCode(
                StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected self-config outcome.")),
        };
    }

    /// <summary>Ingests a batch of discovery candidates the caller instance observed. Same self-scope +
    /// consent gate as <see cref="GetSelf"/>; a malformed candidate is dropped rather than rejecting the whole batch. Over-large batch ⇒ 400.</summary>
    [HttpPost("discovery-candidates")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PostDiscoveryCandidates(
        [FromBody] List<DiscoveryCandidateEnvelope> candidates, CancellationToken cancellationToken)
    {
        if (candidates is null)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A discovery-candidates batch body is required."));
        }

        if (candidates.Count > MaxIngestBatchSize)
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                $"A discovery-candidates batch may contain at most {MaxIngestBatchSize} items."));
        }

        if (!TryGetSelfInstanceId(out var instanceId))
        {
            return SelfScopeDenied();
        }

        var outcome = await discoveryIngestService.IngestCandidatesAsync(instanceId, candidates, cancellationToken);
        return MapIngestOutcome(outcome);
    }

    /// <summary>Ingests a batch of hardware-inventory records; same self-scope + consent gate as
    /// <see cref="PostDiscoveryCandidates"/>. Upserts idempotently by (NodeName, DevicePath) and drops records missing either, with a non-/dev/ path, or with a path outside every host path the workload was consented to inspect.</summary>
    [HttpPost("hardware-inventory")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PostHardwareInventory(
        [FromBody] List<HardwareInventoryEnvelope> inventory, CancellationToken cancellationToken)
    {
        if (inventory is null)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A hardware-inventory batch body is required."));
        }

        if (inventory.Count > MaxIngestBatchSize)
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                $"A hardware-inventory batch may contain at most {MaxIngestBatchSize} items."));
        }

        if (!TryGetSelfInstanceId(out var instanceId))
        {
            return SelfScopeDenied();
        }

        var outcome = await discoveryIngestService.IngestInventoryAsync(instanceId, inventory, cancellationToken);
        return MapIngestOutcome(outcome);
    }

    private IActionResult MapIngestOutcome(WorkloadSelfIngestOutcome outcome) => outcome switch
    {
        WorkloadSelfIngestOutcome.Success => NoContent(),

        WorkloadSelfIngestOutcome.NotFound =>
            NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workload instance not found.")),

        WorkloadSelfIngestOutcome.NotConsented => StatusCode(
            StatusCodes.Status403Forbidden,
            CreateProblem(
                StatusCodes.Status403Forbidden,
                "This workload instance has not consented to the callsBackendRest privilege.")),

        _ => StatusCode(
            StatusCodes.Status500InternalServerError,
            CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected discovery-ingest outcome.")),
    };

    private ObjectResult SelfScopeDenied() => StatusCode(
        StatusCodes.Status403Forbidden,
        CreateProblem(
            StatusCodes.Status403Forbidden,
            "This endpoint is scoped to a workload instance and requires a workload-rest principal."));

    private bool TryGetSelfInstanceId(out Guid instanceId)
    {
        instanceId = Guid.Empty;
        var claim = User.FindFirst(WorkloadRestClaims.InstanceIdClaim)?.Value;
        return !string.IsNullOrWhiteSpace(claim) && Guid.TryParse(claim, out instanceId);
    }
}
