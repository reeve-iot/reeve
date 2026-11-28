using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public abstract record MonitorInput;
public sealed record StartRequested(string ProfileName) : MonitorInput { public BabyMonitorHeardEntry? Heard { get; init; } }
public sealed record StartAnswered(int Seq, ApiOutcome<BabyMonitorSessionResponse> Outcome) : MonitorInput { public TimeSpan? ReceivedAt { get; init; } }
public sealed record HeartbeatAnswered(int Seq, ApiOutcome<BabyMonitorStateResponse> Outcome) : MonitorInput { public TimeSpan? ReceivedAt { get; init; } }
public sealed record MessageArrived(BabyMonitorMessage Message) : MonitorInput;
public sealed record AcknowledgeRequested(Guid? EpisodeId) : MonitorInput;
public sealed record AcknowledgeAnswered(Guid EpisodeId, ApiOutcomeKind Kind) : MonitorInput;
public sealed record TestRequested() : MonitorInput;
public sealed record TestAnswered(ApiOutcomeKind Kind) : MonitorInput;
public sealed record StopRequested(StopReason Reason) : MonitorInput;
public sealed record ConnectionRestored() : MonitorInput;
public sealed record DeadManFired() : MonitorInput;
public sealed record Tick() : MonitorInput;

public abstract record MonitorEffect(Guid ProfileId);
public sealed record PostSession(Guid ProfileId, int Seq) : MonitorEffect(ProfileId);
public sealed record PutHeartbeat(Guid ProfileId, Guid SessionId, int Seq) : MonitorEffect(ProfileId);
public sealed record DeleteSession(Guid ProfileId, Guid SessionId) : MonitorEffect(ProfileId);
public sealed record PostAcknowledge(Guid ProfileId, Guid EpisodeId) : MonitorEffect(ProfileId);
public sealed record PostTestAlert(Guid ProfileId, Guid SessionId) : MonitorEffect(ProfileId);
public sealed record RingStarted(Guid ProfileId, RingKind Kind, Guid? EpisodeId) : MonitorEffect(ProfileId);
public sealed record ShowNotice(Guid ProfileId, NoticeKind Kind, string? Subject) : MonitorEffect(ProfileId);
public sealed record ContactSucceeded(Guid ProfileId) : MonitorEffect(ProfileId);
public sealed record SessionStopped(Guid ProfileId, StopReason Reason) : MonitorEffect(ProfileId);
public sealed record RefreshProfiles(Guid ProfileId) : MonitorEffect(ProfileId);

public sealed record MonitorStep(MonitorSession Session, IReadOnlyList<MonitorEffect> Effects);
