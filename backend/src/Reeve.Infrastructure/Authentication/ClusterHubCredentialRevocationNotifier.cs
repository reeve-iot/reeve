using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public sealed class ClusterHubCredentialRevocationNotifier(IClusterBus bus) : IHubCredentialRevocationNotifier
{
    public Task RevokeCredentialAsync(HubCredentialKind kind, string credentialId, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked,
            HubRevocationHint.ForCredential(kind, credentialId), cancellationToken);

    public Task RevokeCredentialsAsync(HubCredentialKind kind, IReadOnlyCollection<string> credentialIds, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, HubRevocationHint.ForCredentials(kind, credentialIds), cancellationToken);

    public Task RevokeUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, new HubRevocationHint(null, null, userId), cancellationToken);
}
