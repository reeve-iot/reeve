using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Api.Controllers;

/// <summary>The workloads of an installed plugin type whose recorded consent no longer covers what they require, and
/// the operator's renewed consent for them. Reading needs <c>integrations.manage</c>; consenting also needs
/// <c>workloads.approve</c>.</summary>
[ApiController]
[Route("api/workloads/consent")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadConsentRenewalController(IWorkloadConsentRenewalService renewal) : ReeveControllerBase
{
    /// <summary>Lists the workloads of <paramref name="pluginTypeId"/> whose recorded consent does not cover them.</summary>
    [HttpGet("{pluginTypeId}")]
    [ProducesResponseType<WorkloadConsentRenewalResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadConsentRenewalResponse>> Get(string pluginTypeId, CancellationToken cancellationToken)
        => Ok(await renewal.ReadAsync(pluginTypeId, cancellationToken));

    /// <summary>Records consent for what those workloads require now, as reviewed under the echoed fingerprint, and lets
    /// consent enforcement resume them; answers what is still not covered. Answers 409 when the requirements changed
    /// since they were reviewed, or when a workload changed in a way only a reinstall of the plugin can consent to.</summary>
    [HttpPost("{pluginTypeId}")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<WorkloadConsentRenewalResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WorkloadConsentRenewalResponse>> Renew(
        string pluginTypeId, [FromBody] WorkloadConsentRenewalRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        return Ok(await renewal.RenewAsync(userId, pluginTypeId, request.RequirementsFingerprint, cancellationToken));
    }
}
