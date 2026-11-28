using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/automations/webhooks")]
[Authorize(AuthorizationPolicies.AccessToken)]
[Authorize(PermissionCodes.AutomationsManage)]
[NoResponseCompression]
public sealed class WebhookManagementController(IWebhookManagementService webhookManagementService) : ReeveControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<WebhookResponse>>> GetWebhooks(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var webhooks = await webhookManagementService.GetWebhooksAsync(userId, cancellationToken);
        return Ok(webhooks);
    }

    [HttpGet("{webhookId}/invocations")]
    public async Task<ActionResult<IReadOnlyList<WebhookInvocationResponse>>> GetInvocations(
        string webhookId,
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        if (limit < 1 || limit > 1000)
            limit = 50;

        var invocations = await webhookManagementService.GetInvocationsAsync(userId, webhookId, limit, cancellationToken);
        return Ok(invocations);
    }

    [HttpPost("{webhookId}/replay/{invocationId}")]
    public async Task<IActionResult> ReplayInvocation(
        string webhookId,
        Guid invocationId,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var result = await webhookManagementService.ReplayInvocationAsync(userId, webhookId, invocationId, cancellationToken);
        if (result)
            return Ok(new { Message = "Invocation replayed successfully" });

        return NotFound(new { Message = "Invocation not found" });
    }
}
