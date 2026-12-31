using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.UserPreferences;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/users/me/preferences")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
public sealed class UserPreferencesController(IUserPreferencesService preferencesService) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<UserPreferencesResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<UserPreferencesResponse>> Get(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        return Ok(await preferencesService.GetAsync(userId, cancellationToken));
    }

    [HttpPut]
    [ProducesResponseType<UserPreferencesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<UserPreferencesResponse>> Put(
        [FromBody] UpdateUserPreferencesRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        if (request.FavoriteDeviceIds is null && request.CustomProperties is null)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "FavoriteDeviceIds or CustomProperties is required."));
        }

        try
        {
            return Ok(await preferencesService.UpdateAsync(userId, request, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("favorites/{deviceId:guid}")]
    [ProducesResponseType<UserPreferencesResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<UserPreferencesResponse>> AddFavorite(Guid deviceId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        return Ok(await preferencesService.AddFavoriteAsync(userId, deviceId, cancellationToken));
    }

    [HttpDelete("favorites/{deviceId:guid}")]
    [ProducesResponseType<UserPreferencesResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<UserPreferencesResponse>> RemoveFavorite(Guid deviceId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        return Ok(await preferencesService.RemoveFavoriteAsync(userId, deviceId, cancellationToken));
    }
}
