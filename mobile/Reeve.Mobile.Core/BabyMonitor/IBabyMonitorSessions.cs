using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public sealed record MonitorSessionView(
    Guid ProfileId,
    string ProfileName,
    MonitorPhase Phase,
    RingKind? Ring,
    LossKind? Loss,
    BabyMonitorStateResponse? State,
    Guid? OpenEpisodeId,
    StopReason? LastStop,
    IReadOnlyList<LossKind> LossLatch,
    bool HasAlarm = false);

public enum BabyMonitorNotificationAction { Acknowledge }

public static class BabyMonitorNotificationActions
{
    public static BabyMonitorNotificationAction? Parse(string? name) => name switch
    {
        nameof(BabyMonitorNotificationAction.Acknowledge) or "IAmGoing" => BabyMonitorNotificationAction.Acknowledge,
        _ => null,
    };
}

public interface IBabyMonitorSessions
{
    IReadOnlyList<MonitorSessionView> Snapshot { get; }

    event Action? Changed;

    event Action<Guid>? ProfilesChanged;

    Task<IReadOnlyList<Guid>> StartAsync(
        IReadOnlyList<BabyMonitorMyProfileResponse> profiles, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? existingProfileIds = null);

    Task StopAsync(Guid profileId);

    Task StopAllAsync(StopReason reason, TimeSpan deleteBudget);

    Task AcknowledgeAsync(Guid profileId, Guid? episodeId);

    Task SendTestAsync(Guid profileId);

    Task HandleNotificationActionAsync(Guid profileId, int slot, BabyMonitorNotificationAction? action, Guid? episodeId);

    Task OnDeadManFiredAsync();

    Task OnBootCompletedAsync();

    Task OnPackageReplacedAsync();

    Task ReconcileOrphansAsync();

    Task EnsureOwnerAsync(Guid? userId);
}
