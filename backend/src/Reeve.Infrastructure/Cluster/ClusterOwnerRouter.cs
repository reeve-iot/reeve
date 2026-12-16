using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Infrastructure.Cluster;

public sealed partial class ClusterOwnerRouter(
    ReplicaRelayEnvelope envelope,
    Lazy<IClusterAsk> ask,
    ILogger<ClusterOwnerRouter> logger) : IOwnerRouter
{
    public TimeSpan SendOverhead => ClusterAskReplicaRequestRelay.AskShare;

    public async Task<OwnerAnswer> AskOwnerAsync(
        OwnerKey key, string kind, string payload, OwnerBudget budget, CancellationToken cancellationToken)
    {
        if (envelope.SealedRequestSize(kind, payload, processAddressed: false) > ClusterAskReplicaRequestRelay.MaxPayload)
            return new OwnerAnswer.NotRun(OwnerNotRunReason.TooLarge);

        var request = new ReplicaRelayRequest(Guid.NewGuid(), kind, null, payload);
        var result = await ask.Value.AskBoundedAsync(
            key.Kind, key.Key, envelope.SealRequest(request), budget.Answer + SendOverhead, budget.Take, budget.OwnerWait, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return OwnerAnswers.FromAsk(result, Open(result, request, key));
    }

    private ReplicaRelayAnswer? Open(AskResult result, ReplicaRelayRequest request, OwnerKey key)
    {
        if (result.Outcome != AskOutcome.Answered)
            return null;
        if (result.Error is not null)
        {
            LogTransportError(request.Id, request.Type, LogValue.Safe(key.Kind), LogValue.Safe(key.Key));
            return null;
        }

        var answer = envelope.OpenAnswer(result.Response, request.Id);
        if (answer is null)
            LogUnopened(request.Id, request.Type, LogValue.Safe(key.Kind), LogValue.Safe(key.Key));
        return answer;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Request {RequestId} ({Kind}) to the owner of {OwnedKind}/{Key} ended with a transport error.")]
    private partial void LogTransportError(Guid requestId, string kind, string? ownedKind, string? key);

    [LoggerMessage(Level = LogLevel.Error, Message = "The answer of the owner of {OwnedKind}/{Key} to request {RequestId} ({Kind}) did not open.")]
    private partial void LogUnopened(Guid requestId, string kind, string? ownedKind, string? key);
}
