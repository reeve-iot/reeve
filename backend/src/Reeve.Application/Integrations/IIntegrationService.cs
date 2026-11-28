using Reeve.Contracts;

namespace Reeve.Application.Integrations;

public interface IIntegrationService
{
    Task<IntegrationsResponse> GetIntegrationsAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<OidcSettingsResponse> UpdateOidcAsync(Guid actorUserId, UpdateOidcSettingsRequest request, CancellationToken cancellationToken = default);

    Task<IntegrationHealthResponse> GetHealthAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<TestNotificationResponse> TestNotificationAsync(Guid actorUserId, Guid instanceId, TestNotificationRequest request, CancellationToken cancellationToken = default);
}
