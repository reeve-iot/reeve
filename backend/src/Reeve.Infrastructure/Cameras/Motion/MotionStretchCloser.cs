using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras.Motion;

internal enum MotionCloseOutcome
{
    Closed,

    AlreadyClosed,

    Dropped,

    Rearmed,

    HeldElsewhere,

    Failed,
}

internal sealed partial class MotionStretchCloser : IDisposable
{
    private readonly IMotionStretchLedger ledger;
    private readonly IMotionCameraCheck cameras;
    private readonly IMotionEdgePublisher edges;
    private readonly TimeProvider time;
    private readonly ILogger<MotionStretchCloser> logger;
    private readonly CancellationToken hostStopping;
    private readonly ConcurrentDictionary<string, ITimer> timers = new();
    private readonly ConcurrentDictionary<string, int> failures = new();
    private int disposed;

    public MotionStretchCloser(
        IMotionStretchLedger ledger,
        IMotionCameraCheck cameras,
        IMotionEdgePublisher edges,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILogger<MotionStretchCloser> logger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(cameras);
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);
        this.ledger = ledger;
        this.cameras = cameras;
        this.edges = edges;
        this.time = time;
        this.logger = logger;
        hostStopping = lifetime.ApplicationStopping;
    }

    public void Arm(Guid cameraId, Guid stretchId, TimeSpan delay)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        var member = MotionKeys.DueMember(cameraId, stretchId);
        var timer = time.CreateTimer(_ => _ = CloseFromTimerAsync(cameraId, stretchId, member), null, delay, Timeout.InfiniteTimeSpan);
        if (timers.TryRemove(member, out var replaced))
        {
            replaced.Dispose();
        }

        timers[member] = timer;
        if (Volatile.Read(ref disposed) != 0 && timers.TryRemove(member, out var late))
        {
            late.Dispose();
        }
    }

    public async Task<int> ProbeAsync(CancellationToken cancellationToken)
    {
        var cutoff = MotionStretchTiming.ProbeCutoff(time.GetUtcNow());
        var overdue = await ledger.GetOverdueAsync(cutoff, MotionStretchTiming.ProbeBatch, cancellationToken).ConfigureAwait(false);
        foreach (var member in overdue)
        {
            if (MotionKeys.TryParseDueMember(member, out var cameraId, out var stretchId))
            {
                await CloseAsync(cameraId, stretchId, cancellationToken).ConfigureAwait(false);
            }
        }

        return overdue.Count;
    }

    public async Task<MotionCloseOutcome> CloseAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken)
    {
        var member = MotionKeys.DueMember(cameraId, stretchId);
        try
        {
            var outcome = await CloseCoreAsync(cameraId, stretchId, cancellationToken).ConfigureAwait(false);
            failures.TryRemove(member, out _);
            if (outcome is MotionCloseOutcome.Closed or MotionCloseOutcome.AlreadyClosed or MotionCloseOutcome.Dropped
                && timers.TryRemove(member, out var done))
            {
                done.Dispose();
            }

            return outcome;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var attempt = failures.AddOrUpdate(member, 1, (_, previous) => previous + 1);
            var delay = MotionStretchTiming.Backoff(attempt);
            logger.LogWarning(
                exception, "Camera {CameraId}: closing motion stretch {StretchId} failed (attempt {Attempt}); trying again in {Delay}.",
                cameraId, stretchId, attempt, delay);
            Arm(cameraId, stretchId, delay);
            return MotionCloseOutcome.Failed;
        }
    }

    private async Task<MotionCloseOutcome> CloseCoreAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken)
    {
        if (await ledger.GetExpectedEndAsync(cameraId, stretchId, cancellationToken).ConfigureAwait(false) is not { } expectedEnd)
        {
            return MotionCloseOutcome.AlreadyClosed;
        }

        var run = await ledger.GetRunStateAsync(cameraId, cancellationToken).ConfigureAwait(false);
        if (run.StretchId == stretchId)
        {
            Arm(cameraId, stretchId, MotionStretchTiming.RearmDelay(time.GetUtcNow(), expectedEnd, run.Lifetime));
            return MotionCloseOutcome.Rearmed;
        }

        if (!await CameraExistsAsync(cameraId, cancellationToken).ConfigureAwait(false))
        {
            await ledger.CompleteAsync(cameraId, stretchId, cancellationToken).ConfigureAwait(false);
            LogStretchDroppedCameraGone(logger, cameraId, stretchId);
            return MotionCloseOutcome.Dropped;
        }

        if (!await ledger.TryClaimAsync(stretchId, cancellationToken).ConfigureAwait(false))
        {
            return MotionCloseOutcome.HeldElsewhere;
        }

        var entry = await ledger.GetEntryAsync(stretchId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            await ledger.CompleteAsync(cameraId, stretchId, cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Camera {CameraId}: motion stretch {StretchId} had no record and was dropped without a stop.", cameraId, stretchId);
            return MotionCloseOutcome.Dropped;
        }

        if (!entry.Announced)
        {
            await edges.PublishStartedAsync(cameraId, stretchId, entry.Onset, cancellationToken).ConfigureAwait(false);
        }

        await edges.PublishStoppedAsync(cameraId, stretchId, MotionStretchTiming.LastHeartbeat(expectedEnd), cancellationToken)
            .ConfigureAwait(false);

        await ledger.CompleteAsync(cameraId, stretchId, cancellationToken).ConfigureAwait(false);
        return MotionCloseOutcome.Closed;
    }

    private async Task<bool> CameraExistsAsync(Guid cameraId, CancellationToken cancellationToken)
    {
        try
        {
            return await cameras.ExistsAsync(cameraId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Camera {CameraId}: could not tell whether it still exists; closing its motion stretch as if it did.", cameraId);
            return true;
        }
    }

    private async Task CloseFromTimerAsync(Guid cameraId, Guid stretchId, string member)
    {
        if (timers.TryRemove(member, out var fired))
        {
            fired.Dispose();
        }

        try
        {
            await CloseAsync(cameraId, stretchId, hostStopping).ConfigureAwait(false);
        }
        catch (Exception) when (hostStopping.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        foreach (var member in timers.Keys)
        {
            if (timers.TryRemove(member, out var timer))
            {
                timer.Dispose();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Camera {CameraId} no longer exists; motion stretch {StretchId} was dropped without a stop.")]
    private static partial void LogStretchDroppedCameraGone(ILogger logger, Guid cameraId, Guid stretchId);
}
