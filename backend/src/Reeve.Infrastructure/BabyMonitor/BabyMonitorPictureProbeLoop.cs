using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorPictureProbeLoop(BabyMonitorPictureBoard board, IBabyMonitorPictureProbe probe, IOptions<BabyMonitorOptions> options,
    TimeProvider time, ILogger<BabyMonitorPictureProbeLoop> logger)
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(1);

    internal sealed class RunState(long startedAt)
    {
        private readonly Lock gate = new();
        private readonly Dictionary<Guid, Task> inFlight = [];
        public long StartedAt { get; } = startedAt;
        public Dictionary<Guid, long> LastStarted { get; } = [];
        public bool IsRunning(Guid camera) { lock (gate) return inFlight.ContainsKey(camera); }
        public void Started(Guid camera, Task finished) { lock (gate) inFlight[camera] = finished; }
        public void Ended(Guid camera) { lock (gate) inFlight.Remove(camera); }
        public Task Settled() { lock (gate) return Task.WhenAll(inFlight.Values.ToArray()); }
    }

    internal RunState BeginRun() => new(time.GetTimestamp());

    internal void Round(RunState run, CancellationToken ct)
    {
        var now = time.GetTimestamp();
        var interval = TimeSpan.FromSeconds(options.Value.PictureProbeIntervalSeconds);
        var warmup = TimeSpan.FromSeconds(options.Value.PictureProbeWarmupSeconds);
        foreach (var (camera, target) in board.Targets())
        {
            if (target.Route is not { } route || run.IsRunning(camera)) continue;
            if (run.LastStarted.TryGetValue(camera, out var last) && time.GetElapsedTime(last, now) < interval) continue;
            run.LastStarted[camera] = now;
            var warmupFrom = target.WarmupFrom is { } stamped && stamped > run.StartedAt ? stamped : run.StartedAt;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            run.Started(camera, finished.Task);
            var withinWarmup = time.GetElapsedTime(warmupFrom, now) < warmup;
            _ = Task.Run(() => ProbeOneAsync(run, camera, route, withinWarmup, finished, ct), CancellationToken.None);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var run = BeginRun();
        using var timer = new PeriodicTimer(Period, time);
        try
        {
            do
            {
                try { Round(run, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { logger.LogError(ex, "Baby monitor picture probe round failed."); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task ProbeOneAsync(RunState run, Guid camera, BabyMonitorCameraRoute route, bool withinWarmup, TaskCompletionSource finished, CancellationToken ct)
    {
        try
        {
            BabyMonitorVerdict? verdict = null;
            try { verdict = await probe.ProbeAsync(route, withinWarmup, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Baby monitor picture probe failed for source {SourceId}; no verdict.", route.ExternalId); }
            if (!ct.IsCancellationRequested) board.Record(camera, route, verdict);
        }
        finally
        {
            run.Ended(camera);
            finished.SetResult();
        }
    }
}
