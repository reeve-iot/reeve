using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Automations;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations;

public sealed class WebhookManagementService(
    ReeveDbContext dbContext,
    IWebhookTriggerService webhookTriggerService,
    IHttpContextAccessor httpContextAccessor,
    IOptions<ApplicationOptions> applicationOptions,
    ILogger<WebhookManagementService> logger) : IWebhookManagementService
{
    public async Task<IReadOnlyList<WebhookResponse>> GetWebhooksAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var triggers = await dbContext.AutomationTriggers
            .Where(t => t.TriggerTypeId == "Webhook" && t.IsEnabled && t.Automation.CreatedByUserId == userId)
            .Include(t => t.Automation)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var webhookIds = triggers
            .Select(t => ExtractWebhookId(t.ConfigurationJson, t.Id))
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList();

        var stats = await dbContext.WebhookInvocations
            .Where(w => webhookIds.Contains(w.WebhookId))
            .GroupBy(w => w.WebhookId)
            .Select(g => new
            {
                WebhookId = g.Key,
                LastInvokedAt = g.Max(w => (DateTimeOffset?)w.Timestamp),
                TotalInvocations = g.Count(),
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var statsById = stats.ToDictionary(s => s.WebhookId);

        var baseUrl = BuildBaseUrl();

        var result = new List<WebhookResponse>();
        var seen = new HashSet<string>();

        foreach (var trigger in triggers)
        {
            var webhookId = ExtractWebhookId(trigger.ConfigurationJson, trigger.Id);
            if (string.IsNullOrEmpty(webhookId) || !seen.Add(webhookId))
                continue;

            statsById.TryGetValue(webhookId, out var stat);
            result.Add(new WebhookResponse(
                webhookId,
                trigger.Automation.Name,
                $"{baseUrl}/api/automations/triggers/webhook/{webhookId}",
                stat?.LastInvokedAt,
                stat?.TotalInvocations ?? 0));
        }

        return result.AsReadOnly();
    }

    public async Task<IReadOnlyList<WebhookInvocationResponse>> GetInvocationsAsync(Guid userId, string webhookId, int limit = 50, CancellationToken cancellationToken = default)
    {
        if (!await UserOwnsWebhookAsync(userId, webhookId, cancellationToken).ConfigureAwait(false))
        {
            return Array.Empty<WebhookInvocationResponse>();
        }

        return await webhookTriggerService.GetInvocationsAsync(webhookId, limit, cancellationToken);
    }

    public async Task<bool> ReplayInvocationAsync(Guid userId, string webhookId, Guid invocationId, CancellationToken cancellationToken = default)
    {
        if (!await UserOwnsWebhookAsync(userId, webhookId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var belongsToWebhook = await dbContext.WebhookInvocations
            .AnyAsync(x => x.Id == invocationId && x.WebhookId == webhookId, cancellationToken).ConfigureAwait(false);

        if (!belongsToWebhook)
        {
            logger.LogWarning("Webhook invocation {InvocationId} not found for webhook {WebhookId}.", invocationId, LogValue.Safe(webhookId));
            return false;
        }

        return await webhookTriggerService.ReplayInvocationAsync(invocationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> UserOwnsWebhookAsync(Guid userId, string webhookId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(webhookId))
        {
            return false;
        }

        var triggers = await dbContext.AutomationTriggers
            .Where(t => t.TriggerTypeId == "Webhook" && t.Automation.CreatedByUserId == userId)
            .Select(t => new { t.Id, t.ConfigurationJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return triggers.Any(t => string.Equals(ExtractWebhookId(t.ConfigurationJson, t.Id), webhookId, StringComparison.Ordinal));
    }

    private string BuildBaseUrl()
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext != null)
        {
            var request = httpContext.Request;
            return $"{request.Scheme}://{request.Host}";
        }

        var configured = applicationOptions.Value.BaseUrl;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.TrimEnd('/');
        }

        logger.LogWarning("No HTTP context and no Application:BaseUrl configured; webhook full URLs will be relative.");
        return string.Empty;
    }

    private string? ExtractWebhookId(string configJson, Guid triggerId)
    {
        try
        {
            var doc = System.Text.Json.JsonDocument.Parse(configJson);
            if (doc.RootElement.TryGetProperty("webhookId", out var idElement))
            {
                return idElement.GetString();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse ConfigurationJson for trigger {TriggerId}.", triggerId);
        }

        return null;
    }
}
