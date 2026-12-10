using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Automations;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/automations/triggers/webhook")]
[AllowAnonymous]
[EnableRateLimiting("webhooks")]
public sealed class WebhookTriggerController(IWebhookTriggerService webhookService) : ReeveControllerBase
{
    [HttpPost("{webhookId}")]
    public async Task<IActionResult> TriggerWebhook(
        string webhookId,
        [FromHeader(Name = "X-Webhook-Secret")] string? secret,
        CancellationToken cancellationToken)
    {
        Request.EnableBuffering();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync(cancellationToken);
        string? body = string.IsNullOrEmpty(rawBody) ? null : rawBody;

        var headers = Request.Headers
            .Where(h => !h.Key.Equals("X-Webhook-Secret", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(h => h.Key, h => h.Value.ToString());

        var sourceIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        var invocationId = await webhookService.TriggerWebhookAsync(
            webhookId,
            string.IsNullOrEmpty(secret) ? null : secret,
            body,
            headers,
            sourceIp,
            cancellationToken);

        if (invocationId is not null)
        {
            return Accepted(new { InvocationId = invocationId, Message = "Webhook accepted for processing." });
        }

        return NotFound(new { Message = "Webhook not found, not active, or invalid secret" });
    }
}
