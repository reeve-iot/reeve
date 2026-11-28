using Reeve.Contracts;

namespace Reeve.Application.Automations;

public interface IWebhookManagementService
{
    Task<IReadOnlyList<WebhookResponse>> GetWebhooksAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WebhookInvocationResponse>> GetInvocationsAsync(Guid userId, string webhookId, int limit = 50, CancellationToken cancellationToken = default);
    Task<bool> ReplayInvocationAsync(Guid userId, string webhookId, Guid invocationId, CancellationToken cancellationToken = default);
}
