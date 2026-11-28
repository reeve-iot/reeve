using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public interface IBabyMonitorApiClient
{
    Task<ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>> GetMyProfilesAsync(CancellationToken cancellationToken);

    Task<ApiOutcome<BabyMonitorSessionResponse>> StartSessionAsync(Guid profileId, string installationId, CancellationToken cancellationToken);

    Task<ApiOutcome<BabyMonitorStateResponse>> HeartbeatAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken);

    Task<ApiOutcomeKind> EndSessionAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken);

    Task<ApiOutcome<BabyMonitorStateResponse>> GetStateAsync(Guid profileId, CancellationToken cancellationToken);

    Task<ApiOutcomeKind> AcknowledgeAsync(Guid profileId, Guid episodeId, CancellationToken cancellationToken);

    Task<ApiOutcomeKind> RequestTestAlertAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken);
}
