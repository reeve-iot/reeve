using Microsoft.Extensions.Logging;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class MotionStretchOpener : IMotionStretchOpener
{
    private readonly IMotionStretchLedger ledger;
    private readonly MotionStretchCloser closer;
    private readonly IMotionEdgePublisher edges;
    private readonly TimeProvider time;
    private readonly ILogger<MotionStretchOpener> logger;

    public MotionStretchOpener(
        IMotionStretchLedger ledger,
        MotionStretchCloser closer,
        IMotionEdgePublisher edges,
        TimeProvider time,
        ILogger<MotionStretchOpener> logger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(closer);
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        this.ledger = ledger;
        this.closer = closer;
        this.edges = edges;
        this.time = time;
        this.logger = logger;
    }

    public async Task OpenAsync(
        Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset arrival, CancellationToken cancellationToken)
    {
        if (await ledger.GetOpenStretchAsync(cameraId, cancellationToken).ConfigureAwait(false) is { } previous && previous != stretchId)
        {
            await ClosePreviousAsync(cameraId, previous, cancellationToken).ConfigureAwait(false);
        }

        var expectedEnd = arrival + CameraMotionReporting.Hold;
        await ledger.WriteOpeningAsync(cameraId, stretchId, onset, expectedEnd, cancellationToken).ConfigureAwait(false);
        expectedEnd = await CatchUpWithGateKeyAsync(cameraId, stretchId, expectedEnd, cancellationToken).ConfigureAwait(false);

        try
        {
            await edges.PublishStartedAsync(cameraId, stretchId, onset, cancellationToken).ConfigureAwait(false);
            try
            {
                await ledger.MarkAnnouncedAsync(stretchId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                throw new MotionStartAnnouncedException(exception);
            }
        }
        finally
        {
            closer.Arm(cameraId, stretchId, MotionStretchTiming.RearmDelay(time.GetUtcNow(), expectedEnd, TimeSpan.Zero));
        }
    }

    private async Task ClosePreviousAsync(Guid cameraId, Guid previous, CancellationToken cancellationToken)
    {
        var outcome = await closer.CloseAsync(cameraId, previous, cancellationToken).ConfigureAwait(false);
        if (outcome != MotionCloseOutcome.HeldElsewhere)
        {
            return;
        }

        try
        {
            var until = time.GetUtcNow() + MotionStretchTiming.PredecessorWait;
            while (await ledger.GetExpectedEndAsync(cameraId, previous, cancellationToken).ConfigureAwait(false) is not null
                   && time.GetUtcNow() is var now && now < until)
            {
                var step = until - now;
                await Task.Delay(step < MotionStretchTiming.PredecessorPoll ? step : MotionStretchTiming.PredecessorPoll, time, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Camera {CameraId}: could not tell whether motion stretch {StretchId} was closed; opening the next one.", cameraId, previous);
        }
    }

    private async Task<DateTimeOffset> CatchUpWithGateKeyAsync(
        Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken)
    {
        try
        {
            var run = await ledger.GetRunStateAsync(cameraId, cancellationToken).ConfigureAwait(false);
            if (run.StretchId == stretchId
                && MotionStretchTiming.EndImpliedByGateKey(time.GetUtcNow(), run.Lifetime, expectedEnd) is { } later)
            {
                await ledger.ExtendExpectedEndAsync(cameraId, stretchId, later, cancellationToken).ConfigureAwait(false);
                return later;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Camera {CameraId}: could not read the gate key of motion stretch {StretchId}; its end stays at the first heartbeat's.", cameraId, stretchId);
        }

        return expectedEnd;
    }
}
