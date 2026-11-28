using Reeve.Contracts;

namespace Reeve.Application.BabyMonitor;

public interface IBabyMonitorProfileService
{
    Task<IReadOnlyCollection<BabyMonitorProfileResponse>> ListAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<BabyMonitorProfileResponse> GetAsync(Guid actorUserId, Guid profileId, CancellationToken cancellationToken = default);

    Task<BabyMonitorProfileResponse> CreateAsync(Guid actorUserId, BabyMonitorProfileRequest request, CancellationToken cancellationToken = default);

    Task<BabyMonitorProfileResponse> UpdateAsync(Guid actorUserId, Guid profileId, BabyMonitorProfileRequest request, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid actorUserId, Guid profileId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<BabyMonitorCandidateResponse>> GetCandidatesAsync(Guid actorUserId, Guid cameraDeviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<BabyMonitorLiveSessionResponse>> ListLiveSessionsAsync(Guid actorUserId, Guid profileId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> GetObservedSoundClassesAsync(Guid actorUserId, Guid cameraDeviceId, CancellationToken cancellationToken = default);
}
