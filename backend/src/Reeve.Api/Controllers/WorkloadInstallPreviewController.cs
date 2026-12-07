using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Infrastructure.Workloads.Preview;

namespace Reeve.Api.Controllers;

/// <summary>Read-only, idempotent install-preview endpoints for a not-yet-installed release. A blocked
/// preview (missing release, absent deployment, unregistered provider) is still <c>200 OK</c> with <c>ok=false</c>, never an HTTP error.</summary>
[ApiController]
[Route("api/workloads/install-preview")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadInstallPreviewController(
    IWorkloadInstallPreviewService previewService) : ReeveControllerBase
{
    private readonly IWorkloadInstallPreviewService previewService = previewService;

    /// <summary>Builds the consent-step projection for <paramref name="request"/>. Idempotent; a malformed
    /// body is 400, every service outcome (including a blocked preview) is 200 with the <c>ok</c> flag.</summary>
    [HttpPost("consent")]
    [ProducesResponseType<WorkloadConsentPreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadConsentPreviewResponse>> Consent(
        [FromBody] WorkloadInstallPreviewRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.RepositoryId == Guid.Empty || string.IsNullOrWhiteSpace(request.Version))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                "A repositoryId and version are required to preview a release."));
        }

        var result = await previewService.GetConsentPreviewAsync(
            request.RepositoryId, request.Version.Trim(), request.Parameters, request.Provider, cancellationToken);
        return Ok(result);
    }

    /// <summary>Runs the chosen provider's preflight against the prospective spec for <paramref name="request"/>.
    /// Idempotent; a malformed body is 400, every outcome (including unregistered provider) is 200 with <c>ok</c>.</summary>
    [HttpPost("preflight")]
    [ProducesResponseType<WorkloadPreflightPreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadPreflightPreviewResponse>> Preflight(
        [FromBody] WorkloadPreflightPreviewRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.RepositoryId == Guid.Empty || string.IsNullOrWhiteSpace(request.Version))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                "A repositoryId and version are required to preview a release."));
        }

        var result = await previewService.GetPreflightAsync(
            request.RepositoryId, request.Version.Trim(), request.Provider, request.Parameters, cancellationToken);
        return Ok(result);
    }
}
