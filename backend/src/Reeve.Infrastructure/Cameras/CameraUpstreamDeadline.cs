using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras;

internal sealed class CameraUpstreamDeadline : IDisposable
{
    private readonly Uri uri;
    private readonly TimeSpan budget;
    private readonly TimeProvider clock;
    private readonly ILogger logger;
    private readonly CancellationTokenSource timer;
    private TimeSpan left;

    public CameraUpstreamDeadline(Uri uri, TimeSpan budget, TimeProvider clock, ILogger logger)
    {
        this.uri = uri;
        this.budget = budget;
        this.clock = clock;
        this.logger = logger;
        left = budget;
        timer = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock);
    }

    public bool HasPassed => timer.IsCancellationRequested;

    public Wait WaitForCamera(CancellationToken cancellationToken) => new(this, cancellationToken);

    public CameraUpstreamUnavailableException CutShort(OperationCanceledException exception)
    {
        logger.LogWarning(exception, "Camera workload at {Authority} did not finish its answer within {Budget}.",
            uri.GetLeftPart(UriPartial.Authority), budget);
        return new CameraUpstreamUnavailableException(
            uri, exception, $"did not finish its answer within {budget.TotalSeconds:0.#} s");
    }

    public void Dispose() => timer.Dispose();

    internal sealed class Wait : IDisposable
    {
        private readonly CameraUpstreamDeadline deadline;
        private readonly CancellationTokenSource linked;
        private readonly long started;

        public Wait(CameraUpstreamDeadline deadline, CancellationToken cancellationToken)
        {
            this.deadline = deadline;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.timer.Token);
            started = deadline.clock.GetTimestamp();
            deadline.timer.CancelAfter(deadline.left);
        }

        public CancellationToken Token => linked.Token;

        public void Dispose()
        {
            deadline.timer.CancelAfter(Timeout.InfiniteTimeSpan);
            var left = deadline.left - deadline.clock.GetElapsedTime(started);
            linked.Dispose();
            if (left > TimeSpan.Zero)
            {
                deadline.left = left;
                return;
            }

            deadline.timer.Cancel();
        }
    }
}
