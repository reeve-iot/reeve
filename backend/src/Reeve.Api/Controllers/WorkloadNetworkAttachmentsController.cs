using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Network;

namespace Reeve.Api.Controllers;

/// <summary>The network-attachment enumeration surface. An empty list is a valid, non-error result:
/// <c>unavailableReason</c> is a field of a 200 response, never an HTTP status.</summary>
[ApiController]
[Route("api/workloads/network-attachments")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadNetworkAttachmentsController(
    INetworkAttachmentEnumerationService enumerationService) : ReeveControllerBase
{
    private readonly INetworkAttachmentEnumerationService enumerationService = enumerationService;

    /// <summary>Lists the attachment targets the effective provider offers. Read-only and always 200, with a
    /// closed-vocabulary <c>unavailableReason</c> when the list is empty for a reason.</summary>
    [HttpGet]
    [ProducesResponseType<WorkloadNetworkAttachmentListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadNetworkAttachmentListResponse>> List(CancellationToken cancellationToken)
    {
        var response = await enumerationService.ListAsync(cancellationToken);
        return Ok(response);
    }
}
