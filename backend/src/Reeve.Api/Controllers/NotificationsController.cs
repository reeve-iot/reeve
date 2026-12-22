using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Notifications;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/notifications")]
[Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
public sealed class NotificationsController(IUserNotificationStore notifications) : ReeveControllerBase
{
    private const int MaxLimit = 50;

    [HttpGet]
    [ProducesResponseType<UserNotificationListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<UserNotificationListResponse>> List(
        [FromQuery] long? after, [FromQuery] int limit = MaxLimit, CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        if (limit is < 1 or > MaxLimit) return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"limit must be between 1 and {MaxLimit}."));
        if (after is not { } afterId)
        {
            return Ok(new UserNotificationListResponse([], await notifications.LatestIdAsync(userId, cancellationToken)));
        }

        var items = await notifications.ReadAsync(userId, afterId, limit, cancellationToken);
        return Ok(new UserNotificationListResponse(items,
            items.Count > 0 ? items[^1].Id : await notifications.LatestIdAsync(userId, cancellationToken)));
    }
}
