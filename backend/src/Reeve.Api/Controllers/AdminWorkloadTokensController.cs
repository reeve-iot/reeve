using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Admin oversight for a workload instance's gateway tokens: list / rotate / revoke only (minting
/// happens elsewhere). A rotate's raw token is returned exactly once and is never persisted or recoverable.</summary>
[ApiController]
[Route("api/admin/workloads/instances/{instanceId:guid}/tokens")]
[Authorize(Policy = PermissionCodes.WorkloadsApprove)]
[NoResponseCompression]
public sealed class AdminWorkloadTokensController(IWorkloadTokenService tokenService) : ReeveControllerBase
{
    private readonly IWorkloadTokenService tokenService = tokenService;

    /// <summary>Lists all tokens (active and revoked) for the workload instance, newest first.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<WorkloadTokenInfo>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<WorkloadTokenInfo>>> List(Guid instanceId, CancellationToken cancellationToken)
    {
        var tokens = await tokenService.ListForInstanceAsync(instanceId, cancellationToken);
        return Ok(tokens);
    }

    /// <summary>Atomically revokes all active tokens and mints one new one; the raw token is returned exactly
    /// once. Any previously-rendered artifact carrying an old token stops working immediately.</summary>
    [HttpPost("rotate")]
    [ProducesResponseType<WorkloadTokenRotateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WorkloadTokenRotateResponse>> Rotate(Guid instanceId, CancellationToken cancellationToken)
    {
        var result = await tokenService.RotateAsync(instanceId, CurrentUserId, cancellationToken: cancellationToken);
        return WorkloadTokenRotationResponses.From(instanceId, result);
    }

    /// <summary>Revokes all active tokens for the instance. Idempotent — returns 200 with empty
    /// <c>revokedTokenIds</c> when nothing was active; the ids let the caller force-close those sessions.</summary>
    [HttpDelete]
    [ProducesResponseType<WorkloadTokenRevocationResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadTokenRevocationResult>> RevokeAll(Guid instanceId, CancellationToken cancellationToken)
    {
        var result = await tokenService.RevokeAllForInstanceAsync(instanceId, CurrentUserId, cancellationToken: cancellationToken);
        return Ok(result);
    }

    /// <summary>Revokes a single token scoped to (tokenId, instanceId): a token id from a different instance is
    /// treated as not-found, never cross-revoked.</summary>
    [HttpDelete("{tokenId:guid}")]
    [ProducesResponseType<WorkloadTokenRevocationResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadTokenRevocationResult>> Revoke(Guid instanceId, Guid tokenId, CancellationToken cancellationToken)
    {
        var result = await tokenService.RevokeAsync(instanceId, tokenId, CurrentUserId, cancellationToken: cancellationToken);
        return Ok(result);
    }
}
