using Reeve.Contracts;

namespace Reeve.Application.BabyMonitor;

public interface IBabyMonitorSessionService
{
    Task<IReadOnlyCollection<BabyMonitorMyProfileResponse>> ListMineAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<BabyMonitorSessionResponse> StartAsync(Guid userId, Guid profileId, BabyMonitorStartSessionRequest request, CancellationToken cancellationToken = default);
    Task<BabyMonitorStateResponse> HeartbeatAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default);
    Task EndAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default);
    Task<BabyMonitorStateResponse> GetStateAsync(Guid userId, Guid profileId, CancellationToken cancellationToken = default);
    Task AcknowledgeAsync(Guid userId, Guid profileId, Guid episodeId, CancellationToken cancellationToken = default);
    Task RequestTestAlertAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default);
}
