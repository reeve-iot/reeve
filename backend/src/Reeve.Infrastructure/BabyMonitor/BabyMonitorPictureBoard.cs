using Reeve.Application.BabyMonitor.Evaluation;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorPictureTarget(BabyMonitorCameraRoute? Route, long? WarmupFrom);

public sealed class BabyMonitorPictureBoard(TimeProvider time)
{
    private readonly Lock gate = new();
    private Dictionary<Guid, BabyMonitorCameraRoute?> targets = [];
    private readonly Dictionary<Guid, long> warmupFrom = [];
    private Dictionary<Guid, (BabyMonitorCameraRoute Route, BabyMonitorVerdict Verdict)> pending = [];

    public void SetTargets(IReadOnlyDictionary<Guid, BabyMonitorCameraRoute?> next, IReadOnlyCollection<Guid> reEnabled)
    {
        lock (gate)
        {
            targets = new(next);
            pending = pending.Where(entry => next.TryGetValue(entry.Key, out var route) && route == entry.Value.Route).ToDictionary();
            if (reEnabled.Count == 0) return;
            var stamp = time.GetTimestamp();
            foreach (var camera in reEnabled) warmupFrom[camera] = stamp;
        }
    }

    public IReadOnlyDictionary<Guid, BabyMonitorPictureTarget> Targets()
    {
        lock (gate) return targets.ToDictionary(entry => entry.Key, entry => new BabyMonitorPictureTarget(entry.Value, warmupFrom.TryGetValue(entry.Key, out var from) ? from : null));
    }

    public void Record(Guid cameraId, BabyMonitorCameraRoute probedRoute, BabyMonitorVerdict? verdict)
    {
        if (verdict is not { } seen) return;
        lock (gate)
        {
            if (targets.TryGetValue(cameraId, out var current) && current == probedRoute) pending[cameraId] = (probedRoute, seen);
        }
    }

    public IReadOnlyDictionary<Guid, BabyMonitorVerdict> TakeNew()
    {
        lock (gate)
        {
            var taken = pending.ToDictionary(entry => entry.Key, entry => entry.Value.Verdict);
            pending = [];
            return taken;
        }
    }

    public void Clear()
    {
        lock (gate) { targets = []; pending = []; warmupFrom.Clear(); }
    }
}
