namespace Reeve.Application.Helpers;

public interface IHelperEvaluationQueue
{
    void Enqueue(HelperEvaluationRequest request);

    ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken);

    int Count { get; }
}

public sealed record HelperEvaluationRequest(
    Guid HelperId,
    string TriggerSource,
    DateTimeOffset EnqueuedAtUtc);
