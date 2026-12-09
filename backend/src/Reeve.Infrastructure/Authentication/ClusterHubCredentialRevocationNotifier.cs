using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public sealed class ClusterHubCredentialRevocationNotifier(IClusterBus bus) : IHubCredentialRevocationNotifier
{
    public Task RevokeCredentialAsync(HubCredentialKind kind, string credentialIdOrRawSessionId, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked,
            HubRevocationHint.ForCredential(kind, credentialIdOrRawSessionId), cancellationToken);

    public Task RevokeCredentialsAsync(HubCredentialKind kind, IReadOnlyCollection<string> credentialIdsOrRawSessionIds, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, HubRevocationHint.ForCredentials(kind, credentialIdsOrRawSessionIds), cancellationToken);

    public Task RevokeUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, new HubRevocationHint(null, null, userId), cancellationToken);
}
