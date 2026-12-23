using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;

namespace Reeve.Api.Hubs;

public sealed class HubCredentialRevocationNotifier(IClusterBus bus, CredentialConnectionRegistry registry) : IHubCredentialRevocationNotifier
{
    public Task RevokeCredentialAsync(HubCredentialKind kind, string credentialIdOrRawSessionId, CancellationToken cancellationToken = default) =>
        PublishAsync(HubRevocationHint.ForCredential(kind, credentialIdOrRawSessionId), cancellationToken);
    public Task RevokeCredentialsAsync(HubCredentialKind kind, IReadOnlyCollection<string> credentialIdsOrRawSessionIds, CancellationToken cancellationToken = default) =>
        PublishAsync(HubRevocationHint.ForCredentials(kind, credentialIdsOrRawSessionIds), cancellationToken);
    public Task RevokeSessionAsync(string sessionKey, CancellationToken cancellationToken = default) =>
        PublishAsync(new HubRevocationHint(HubCredentialKind.Session, sessionKey, null), cancellationToken);
    public Task RevokeUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        PublishAsync(new HubRevocationHint(null, null, userId), cancellationToken);
    private async Task PublishAsync(HubRevocationHint hint, CancellationToken ct)
    {
        registry.Apply(hint);
        await bus.PublishAsync(ClusterChannels.HubCredentialRevoked, hint, ct);
    }
}

public sealed class HubCredentialRevocationListener(IClusterBus bus, CredentialConnectionRegistry registry, IServiceScopeFactory scopeFactory, ILogger<HubCredentialRevocationListener> logger) : IHostedService
{
    private IDisposable? subscription;
    public Task StartAsync(CancellationToken cancellationToken)
    {
        subscription = bus.Subscribe<HubRevocationHint>(ClusterChannels.HubCredentialRevoked,
            (hint, _) => { registry.Apply(hint); return Task.CompletedTask; }, async cancellationToken =>
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<HubCredentialRevalidationService>().RunTickAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Hub credential reconciliation after bus reconnect failed ({ExceptionType}).", exception.GetType().Name);
                }
            });
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken) { subscription?.Dispose(); return Task.CompletedTask; }
}
