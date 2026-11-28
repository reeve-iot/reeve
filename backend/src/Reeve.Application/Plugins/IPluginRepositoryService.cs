using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Plugins;

public interface IPluginRepositoryService
{
    Task<IReadOnlyCollection<PluginRepositoryDto>> ListRepositoriesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<PluginRepositoryDto> AddRepositoryAsync(Guid actorUserId, AddPluginRepositoryRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task DeleteRepositoryAsync(Guid actorUserId, Guid repositoryId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task SyncRepositoryAsync(Guid actorUserId, Guid repositoryId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task SyncRepositorySystemAsync(Guid repositoryId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<PluginRepositoryReleaseDto>> ListReleasesAsync(Guid actorUserId, Guid repositoryId, CancellationToken cancellationToken = default);

    Task<InstallPluginFromRepositoryResponse> InstallAsync(Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<PluginRepositoryDto> SetSigningKeyAsync(Guid actorUserId, Guid repositoryId, SetPluginRepositorySigningKeyRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<TrustedSigningKeyDto>> ListTrustedSigningKeysAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<TrustedSigningKeyDto> TrustSigningKeyAsync(Guid actorUserId, TrustSigningKeyRequest request, CancellationToken cancellationToken = default);

    Task<TrustedSigningKeyDto> RevokeTrustedSigningKeyAsync(Guid actorUserId, Guid trustedKeyId, CancellationToken cancellationToken = default);
}
