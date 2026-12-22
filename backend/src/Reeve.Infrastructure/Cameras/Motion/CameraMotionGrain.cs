using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class CameraMotionGrain(IMotionEdgePublisher edges, IApplicationClock clock, ILogger<CameraMotionGrain> logger)
    : Grain, ICameraMotionGrain
{
    private readonly CameraMotionStretches stretches = new();
    private Task published = Task.CompletedTask;
    private IGrainTimer? closing;

    private DateTimeOffset Now => clock.Time.GetUtcNow();

    public Task HeartbeatAsync(DateTimeOffset? observedAt)
    {
        var now = Now;
        Publish(stretches.CloseLapsed(now));
        Publish(stretches.Heartbeat(observedAt, now));
        CloseWhenLapsed(now);
        return Task.CompletedTask;
    }

    public Task SignalMovedAsync(DateTimeOffset movedAt, TimeSpan quietFor)
    {
        stretches.Moved(movedAt, quietFor, Now);
        return Task.CompletedTask;
    }

    public Task<bool> IsCountedAsync() => Task.FromResult(stretches.IsCounted(Now));

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        Publish(stretches.Close());
        return published.WaitAsync(cancellationToken);
    }

    private void CloseWhenLapsed(DateTimeOffset now)
    {
        if (stretches.EndsAt is not { } end)
        {
            return;
        }

        var due = end > now ? end - now : TimeSpan.Zero;
        if (closing is null)
        {
            closing = this.RegisterGrainTimer(CloseLapsedAsync, new GrainTimerCreationOptions(due, Timeout.InfiniteTimeSpan));
        }
        else
        {
            closing.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private Task CloseLapsedAsync(CancellationToken cancellationToken)
    {
        var now = Now;
        Publish(stretches.CloseLapsed(now));
        CloseWhenLapsed(now);
        return Task.CompletedTask;
    }

    private void Publish(MotionEdge? edge)
    {
        if (edge is { } due)
        {
            published = PublishAfterAsync(published, due);
        }
    }

    private async Task PublishAfterAsync(Task previous, MotionEdge edge)
    {
        await previous;
        try
        {
            await edges.PublishAsync(this.GetPrimaryKey(), edge, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Camera {CameraId}: {EventType} of motion stretch {StretchId} was not delivered completely.",
                this.GetPrimaryKey(), edge.Started ? DeviceEventTypeTokens.CameraMotionStarted : DeviceEventTypeTokens.CameraMotionStopped, edge.StretchId);
        }
    }
}
