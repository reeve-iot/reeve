namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorSessionRecord(Guid SessionId, Guid UserId, string InstallationId);
public sealed record BabyMonitorSessionList(IReadOnlyList<BabyMonitorSessionRecord> Live, IReadOnlyList<BabyMonitorSessionRecord> Lapsed)
{
    public static readonly BabyMonitorSessionList Empty = new([], []);
}
public interface IBabyMonitorSessionStore
{
    Task<Guid> CreateAsync(Guid profileId, Guid userId, string installationId, CancellationToken cancellationToken);
    Task<BabyMonitorSessionRecord?> GetAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken);
    Task<bool> TryRenewAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken);
    Task DeleteAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken);
    Task<BabyMonitorSessionList> ListAsync(Guid profileId, CancellationToken cancellationToken);
}
