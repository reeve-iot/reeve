using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Applications;

namespace Reeve.Api.Controllers;

/// <summary>Applications: workload groups Reeve ships and the operator deploys, starts, stops and removes.</summary>
[ApiController]
[Route("api/applications")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
public sealed class ApplicationsController(IWorkloadApplicationService applications) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    /// <summary>The application types this build can deploy.</summary>
    [HttpGet("types")]
    [ProducesResponseType<IReadOnlyList<ApplicationTypeDto>>(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ApplicationTypeDto>> Types() => Ok(applications.ListTypes());

    /// <summary>The deployed applications.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ApplicationDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ApplicationDto>>> List(CancellationToken cancellationToken)
        => Ok(await applications.ListAsync(cancellationToken));

    /// <summary>One deployed application.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<ApplicationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ApplicationDto>> Get(Guid id, CancellationToken cancellationToken)
        => Ok(await applications.GetAsync(id, cancellationToken));

    /// <summary>What deploying an application of <paramref name="typeId"/> with the proposed values would require.
    /// A deployment that cannot be previewed is still 200, with <c>consent.ok</c> false.</summary>
    [HttpPost("types/{typeId}/preview")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<ApplicationPreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApplicationPreviewResponse>> Preview(
        string typeId, [FromBody] ApplicationPreviewRequest? request, CancellationToken cancellationToken)
        => Ok(await applications.PreviewAsync(typeId, request ?? new ApplicationPreviewRequest(), cancellationToken));

    /// <summary>Deploys an application of <paramref name="typeId"/>. The request is the operator's consent to what
    /// the preview listed, so it answers 409 when the requirements changed since.</summary>
    [HttpPost("types/{typeId}/deploy")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<ApplicationDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApplicationDto>> Deploy(
        string typeId, [FromBody] ApplicationDeployRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        var deployed = await applications.DeployAsync(userId, typeId, request, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = deployed.Id }, deployed);
    }

    /// <summary>What updating the application to the version this build has would require with the proposed values.
    /// An update whose consent cannot be previewed is still 200, with <c>consent.ok</c> false.</summary>
    [HttpPost("{id:guid}/update/preview")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<ApplicationUpdatePreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApplicationUpdatePreviewResponse>> PreviewUpdate(
        Guid id, [FromBody] ApplicationUpdatePreviewRequest? request, CancellationToken cancellationToken)
        => Ok(await applications.PreviewUpdateAsync(id, request ?? new ApplicationUpdatePreviewRequest(), cancellationToken));

    /// <summary>Starts updating the application to the version this build has. The request is the operator's
    /// consent to what the update preview listed, so it answers 409 when the requirements changed since. The update
    /// runs as a workload update, read through <c>api/workloads/updates</c>.</summary>
    [HttpPost("{id:guid}/update")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<ApplicationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApplicationDto>> Update(
        Guid id, [FromBody] ApplicationUpdateRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        return Ok(await applications.UpdateAsync(userId, id, request, cancellationToken));
    }

    /// <summary>Starts or stops an application. A stopped application keeps its workloads and their data, held.</summary>
    [HttpPut("{id:guid}/enabled")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<ApplicationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ApplicationDto>> SetEnabled(
        Guid id, [FromBody] ApplicationEnabledRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        return Ok(await applications.SetEnabledAsync(userId, id, request.Enabled, cancellationToken));
    }

    /// <summary>Removes an application and tears its workloads down. Their volumes are kept unless
    /// <paramref name="purgeData"/> is set.</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Remove(Guid id, [FromQuery] bool purgeData, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        await applications.RemoveAsync(userId, id, purgeData, cancellationToken);
        return NoContent();
    }
}
