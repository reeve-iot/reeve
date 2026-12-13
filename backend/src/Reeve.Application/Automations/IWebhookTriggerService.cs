using Reeve.Contracts;

namespace Reeve.Application.Automations;

public interface IWebhookTriggerService
{
    void RegisterWebhook(string webhookId, Guid ownerUserId, string? secret, Func<CancellationToken, Task> callback);
    void UnregisterWebhook(string webhookId);
    Task<Guid?> TriggerWebhookAsync(string webhookId, string? secret, string? body, IReadOnlyDictionary<string, string>? headers, string? sourceIp, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WebhookInvocationResponse>> GetInvocationsAsync(Guid ownerUserId, string webhookId, int limit = 50, CancellationToken cancellationToken = default);
    Task<bool> ReplayInvocationAsync(Guid ownerUserId, string webhookId, Guid invocationId, CancellationToken cancellationToken = default);
}
