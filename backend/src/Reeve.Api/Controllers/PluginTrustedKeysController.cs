using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Plugins;
using Reeve.Contracts;

namespace Reeve.Api.Controllers;

/// <summary>Trusted publisher signing keys. A sibling of <see cref="PluginRepositoriesController"/>, not nested,
/// because a key is NOT scoped to one repository — it verifies releases anywhere.</summary>
[ApiController]
[Route("api/plugins/trusted-keys")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PluginTrustedKeysController(
    IPluginRepositoryService pluginRepositoryService) : ReeveControllerBase
{
    /// <summary>Lists trusted keys, revoked ones included — the record of who trusted what, and when.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<TrustedSigningKeyDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<TrustedSigningKeyDto>>> List(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        try
        {
            return Ok(await pluginRepositoryService.ListTrustedSigningKeysAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    /// <summary>Trusts a publisher key globally and re-verifies every installed plugin it can reach.
    /// Idempotent for an active key; reinstates a revoked one.</summary>
    [HttpPost]
    [ProducesResponseType<TrustedSigningKeyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TrustedSigningKeyDto>> Trust(
        [FromBody] TrustSigningKeyRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        try
        {
            return Ok(await pluginRepositoryService.TrustSigningKeyAsync(userId, request, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    /// <summary>Withdraws trust and re-verifies. The row survives revocation so "who admitted this
    /// key?" stays answerable later.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType<TrustedSigningKeyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TrustedSigningKeyDto>> Revoke(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        try
        {
            return Ok(await pluginRepositoryService.RevokeTrustedSigningKeyAsync(userId, id, cancellationToken));
        }
        catch (PluginInstallFailedException ex) when (ex.Reason == "trusted_key_not_found")
        {
            return StatusCode(StatusCodes.Status404NotFound,
                CreateProblemWithCode(StatusCodes.Status404NotFound, ex.Message, ex.Reason));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }
}
