using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

public interface IObjectStorageAdministrationService
{
    Task<ObjectStorageBackendStateDto> GetBackendStateAsync(CancellationToken ct = default);

    Task<ObjectStorageMigrationStateDto> GetMigrationStateAsync(CancellationToken ct = default);

    Task<ObjectStorageProviderDto> AddProviderAsync(ObjectStorageProviderRequest request, CancellationToken ct = default);

    Task<ObjectStorageProviderDto> UpdateProviderAsync(string name, ObjectStorageProviderRequest request, CancellationToken ct = default);

    Task RemoveProviderAsync(string name, CancellationToken ct = default);

    Task<SwitchBackendResult> StartSwitchAsync(SwitchBackendRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken ct = default);

    Task<long> PurgeOldBackendAsync(CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken ct = default);

    Task<ObjectStorageMigrationStateDto> AbortMigrationAsync(
        Guid actorUserId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken ct = default);
}

public sealed class BackendSwitchRefusedException : Exception
{
    public BackendSwitchRefusedException(string message) : base(message) { }
}

public sealed class StorageProviderRefusedException(string code, string detail) : Exception(detail)
{
    public string Code { get; } = code;
}
