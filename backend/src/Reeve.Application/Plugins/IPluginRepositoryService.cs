using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Plugins;

public interface IPluginRepositoryService
{
    Task<IReadOnlyCollection<PluginRepositoryDto>> ListRepositoriesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<PluginRepositoryDto> AddRepositoryAsync(Guid actorUserId, AddPluginRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task DeleteRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task SyncRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task SyncRepositorySystemAsync(Guid repositoryId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<PluginRepositoryReleaseDto>> ListReleasesAsync(Guid actorUserId, Guid repositoryId, CancellationToken cancellationToken = default);

    Task<InstallPluginFromRepositoryResponse> InstallApprovedUpdateAsync(Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, PluginGrantReading reviewed, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<InstallPluginFromRepositoryResponse> InstallAsync(Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<PluginRepositoryDto> SetSigningKeyAsync(Guid actorUserId, Guid repositoryId, SetPluginRepositorySigningKeyRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<TrustedSigningKeyDto>> ListTrustedSigningKeysAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<TrustedSigningKeyDto> TrustSigningKeyAsync(Guid actorUserId, TrustSigningKeyRequest request, CancellationToken cancellationToken = default);

    Task<TrustedSigningKeyDto> RevokeTrustedSigningKeyAsync(Guid actorUserId, Guid trustedKeyId, CancellationToken cancellationToken = default);
}
