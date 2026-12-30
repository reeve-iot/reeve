using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras;

internal sealed class CameraUpstreamDeadline(Uri uri, TimeSpan budget, TimeProvider clock, ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource timer = new(budget, clock);

    public bool HasPassed => timer.IsCancellationRequested;

    public CancellationTokenSource LinkedTo(CancellationToken cancellationToken) =>
        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);

    public CameraUpstreamUnavailableException CutShort(OperationCanceledException exception)
    {
        logger.LogWarning(exception, "Camera workload at {Authority} did not finish its answer within {Budget}.",
            uri.GetLeftPart(UriPartial.Authority), budget);
        return new CameraUpstreamUnavailableException(
            uri, exception, $"did not finish its answer within {budget.TotalSeconds:0.#} s");
    }

    public void Dispose() => timer.Dispose();
}
