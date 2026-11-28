using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NoOpHelperEvaluationQueue : IHelperEvaluationQueue
{
    public int Count => 0;

    public void Enqueue(HelperEvaluationRequest request) { }

    public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(new HelperEvaluationRequest(Guid.Empty, "none", DateTimeOffset.MinValue));
}
