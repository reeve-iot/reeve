using Reeve.Contracts;

namespace Reeve.Infrastructure.Cameras.Motion;

internal readonly record struct MotionEdge(Guid StretchId, bool Started, DateTimeOffset At);

internal sealed class CameraMotionStretches
{
    private Stretch? running;
    private PtzQuietWindow? quiet;

    public DateTimeOffset? EndsAt => running?.EndsAt;

    public MotionEdge? Heartbeat(DateTimeOffset? observedAt, DateTimeOffset now)
    {
        switch (MotionGateDecision.Decide(observedAt, now, quiet, running?.Mode))
        {
            case HeartbeatDecision.ExtendCounted or HeartbeatDecision.ExtendMasked:
                running = running! with { LastHeartbeat = now };
                return null;
            case HeartbeatDecision.StartMasked:
                running = new Stretch(Guid.NewGuid(), MotionStretchMode.Masked, now);
                return null;
            case HeartbeatDecision.StartCounted:
                running = new Stretch(Guid.NewGuid(), MotionStretchMode.Counted, now);
                return new MotionEdge(running.Id, Started: true, MotionGateDecision.ObservedAt(observedAt, now));
            default:
                return null;
        }
    }

    public MotionEdge? CloseLapsed(DateTimeOffset now) => running is { } stretch && stretch.EndsAt <= now ? Close() : null;

    public MotionEdge? Close()
    {
        var closed = running;
        running = null;
        return closed is { Mode: MotionStretchMode.Counted } ? new MotionEdge(closed.Id, Started: false, closed.LastHeartbeat) : null;
    }

    public void Moved(DateTimeOffset movedAt, TimeSpan quietFor, DateTimeOffset now)
    {
        var from = quiet is { } open && now < open.Until + CameraMotionReporting.Hold ? open.From : MotionGateDecision.ObservedAt(movedAt, now);
        quiet = new PtzQuietWindow(from, now + quietFor);
    }

    public bool IsCounted(DateTimeOffset now) => running is { Mode: MotionStretchMode.Counted } stretch && now < stretch.EndsAt;

    private sealed record Stretch(Guid Id, MotionStretchMode Mode, DateTimeOffset LastHeartbeat)
    {
        public DateTimeOffset EndsAt => LastHeartbeat + CameraMotionReporting.Hold;
    }
}
