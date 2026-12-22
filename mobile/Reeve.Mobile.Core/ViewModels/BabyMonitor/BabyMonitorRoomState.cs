using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Core.ViewModels.BabyMonitor;

public enum RoomState { Idle, Starting, Watching, Alarm, CameraLost, Offline, FailedToLoad }

public sealed record BabyMonitorStatus(ReadinessLight Light, string Headline);

public static class BabyMonitorRoomStates
{
    public static RoomState Of(MonitorSessionView? session)
    {
        if (session is null || session.Phase == MonitorPhase.Off)
        {
            return RoomState.Idle;
        }

        var health = session.State?.Health ?? [];
        var pictureLost = health.Contains(BabyMonitorHealth.CameraOffline) || health.Contains(BabyMonitorHealth.NoPicture);
        return session.Phase switch
        {
            MonitorPhase.Alarming => RoomState.Alarm,
            _ when session.HasAlarm => RoomState.Alarm,
            MonitorPhase.ConnectionLost => session.Loss is LossKind.CameraOffline or LossKind.NotListening or LossKind.NoPicture or LossKind.CameraHealth ? RoomState.CameraLost : RoomState.Offline,
            MonitorPhase.Starting => pictureLost ? RoomState.CameraLost : RoomState.Starting,
            MonitorPhase.Active => pictureLost ? RoomState.CameraLost : RoomState.Watching,
            _ => RoomState.Offline,
        };
    }

    public static RoomState Worst(IEnumerable<RoomState> states)
        => states.DefaultIfEmpty(RoomState.Idle).MaxBy(Rank);

    public static bool IsLive(RoomState state) => state is not (RoomState.Idle or RoomState.FailedToLoad);

    public static bool FetchesStill(RoomState state) => state == RoomState.Idle;

    public static ReadinessLight LightOf(RoomState state) => state switch
    {
        RoomState.Alarm or RoomState.Offline or RoomState.CameraLost => ReadinessLight.Red,
        RoomState.FailedToLoad => ReadinessLight.Amber,
        RoomState.Starting => ReadinessLight.Info,
        _ => ReadinessLight.Green,
    };

    public static BabyMonitorStatus Status(RoomState worstRoom, bool anyRunning, ReadinessLight server, ReadinessLight evaluator, ReadinessLight readiness)
    {
        ReadinessLight[] lights = [LightOf(worstRoom), server, evaluator, readiness];
        var light = lights.Contains(ReadinessLight.Red) ? ReadinessLight.Red
            : lights.Contains(ReadinessLight.Amber) ? ReadinessLight.Amber
            : lights.Contains(ReadinessLight.Info) ? ReadinessLight.Info
            : ReadinessLight.Green;
        var headline = worstRoom switch
        {
            RoomState.Alarm or RoomState.Offline or RoomState.CameraLost => "Needs attention",
            _ when light == ReadinessLight.Red => anyRunning ? "Needs attention" : "Not ready",
            RoomState.FailedToLoad => "Can't load your rooms",
            RoomState.Starting => "Starting",
            _ when light == ReadinessLight.Amber => "Needs a look",
            _ when light == ReadinessLight.Info => anyRunning ? "Watching" : "Readiness not checked",
            _ => anyRunning ? "Watching" : "Ready to watch",
        };
        return new BabyMonitorStatus(light, headline);
    }

    private static int Rank(RoomState state) => state switch
    {
        RoomState.Alarm => 6,
        RoomState.Offline => 5,
        RoomState.CameraLost => 4,
        RoomState.FailedToLoad => 3,
        RoomState.Starting => 2,
        RoomState.Watching => 1,
        _ => 0,
    };
}
