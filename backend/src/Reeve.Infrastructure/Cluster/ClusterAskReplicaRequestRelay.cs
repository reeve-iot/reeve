using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Infrastructure.Cluster;

public sealed class ClusterAskReplicaRequestRelay(
    ReplicaProcessIdentity identity,
    ReeveMemberAskDispatcher dispatcher,
    ReplicaRelayEnvelope envelope,
    Lazy<IClusterAsk> ask,
    IClusterStatus status,
    TimeProvider time,
    ILogger<ClusterAskReplicaRequestRelay> logger) : IReplicaRequestRelay
{
    internal static readonly TimeSpan RosterBound = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan AskShare = TimeSpan.FromSeconds(2);

    public const int MaxPayload = 1024 * 1024;

    public ReplicaProcess Local => identity.Local;

    public bool IsStopping => dispatcher.IsStopping;

    public TimeSpan SendOverhead => RosterBound + AskShare;

    public int MaxPayloadBytes => MaxPayload;

    public int RequestSize(string kind, string payload, bool processAddressed) => envelope.SealedRequestSize(kind, payload, processAddressed);

    public int AnswerSize(string payload) => envelope.SealedAnswerSize(payload);

    public async Task<IReadOnlyList<string>> ListLivePeersAsync()
    {
        using var bound = new CancellationTokenSource(RosterBound, time);
        try
        {
            return ReplicaRunning.RunningPeers(await status.ReadAsync(bound.Token).ConfigureAwait(false), Local.ReplicaId);
        }
        catch (OperationCanceledException ex) when (bound.IsCancellationRequested)
        {
            throw new TimeoutException($"The cluster roster was not read within {RosterBound}.", ex);
        }
    }

    public Task<ReplicaRelayOutcome> SendAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, CancellationToken cancellationToken) =>
        SendAsync(target, kind, payload, answerBudget, takeBudget: null, cancellationToken);

    public Task<ReplicaRelayOutcome> SendAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, TimeSpan takeBudget, CancellationToken cancellationToken) =>
        SendAsync(target, kind, payload, answerBudget, (TimeSpan?)takeBudget, cancellationToken);

    private async Task<ReplicaRelayOutcome> SendAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, TimeSpan? takeBudget, CancellationToken cancellationToken)
    {
        RejectLocal(target);

        var outcome = ReplicaRelayOutcomes.BeforeRoster(Local, target)
            ?? ReplicaRelayOutcomes.FromRoster(await TryReadRosterAsync(cancellationToken).ConfigureAwait(false), target.ReplicaId);
        return outcome
            ?? await AskAsync(target.ReplicaId, kind, target.ProcessId, payload, answerBudget, takeBudget, cancellationToken).ConfigureAwait(false);
    }

    public Task<ReplicaRelayOutcome> SendWithoutRosterAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, TimeSpan takeBudget, CancellationToken cancellationToken)
    {
        RejectLocal(target);
        return ReplicaRelayOutcomes.BeforeRoster(Local, target) is { } outcome
            ? Task.FromResult(outcome)
            : AskAsync(target.ReplicaId, kind, target.ProcessId, payload, answerBudget, takeBudget, cancellationToken);
    }

    private void RejectLocal(ReplicaProcess target)
    {
        if (target == Local)
            throw new ArgumentException("A request for this process runs here, not through the relay.", nameof(target));
    }

    public Task<ReplicaRelayOutcome> SendToReplicaAsync(
        string replicaId, string kind, string payload, TimeSpan answerBudget, CancellationToken cancellationToken) =>
        AskAsync(replicaId, kind, expectedProcess: null, payload, answerBudget, takeBudget: null, cancellationToken);

    public Task<ReplicaRelayOutcome> SendToReplicaAsync(
        string replicaId, string kind, string payload, TimeSpan answerBudget, TimeSpan takeBudget, CancellationToken cancellationToken) =>
        AskAsync(replicaId, kind, expectedProcess: null, payload, answerBudget, takeBudget, cancellationToken);

    public async Task<ReplicaRelayOutcome> SendToOwnerAsync(
        string ownedKind, string key, string kind, string payload, TimeSpan answerBudget, CancellationToken cancellationToken)
    {
        var request = new ReplicaRelayRequest(Guid.NewGuid(), kind, null, payload);
        var sealedRequest = envelope.SealRequest(request);
        var result = await ask.Value.AskAsync(ownedKind, key, sealedRequest, answerBudget + AskShare, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Outcome(result, request, $"the owner of {ownedKind}/{key}");
    }

    public IDisposable Handle(string kind, Func<string, CancellationToken, Task<string>> handler) => dispatcher.Handle(kind, handler);

    private async Task<ClusterStatusRead?> TryReadRosterAsync(CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(RosterBound, time);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            return await status.ReadAsync(call.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning(ex, "The cluster roster was not read within {Bound}; the request was not sent.", RosterBound);
            return null;
        }
    }

    private async Task<ReplicaRelayOutcome> AskAsync(
        string replicaId, string kind, Guid? expectedProcess, string payload, TimeSpan answerBudget, TimeSpan? takeBudget, CancellationToken cancellationToken)
    {
        var request = new ReplicaRelayRequest(Guid.NewGuid(), kind, expectedProcess, payload);
        var sealedRequest = envelope.SealRequest(request);
        var result = await (takeBudget is { } take
                ? ask.Value.AskMemberAsync(replicaId, sealedRequest, answerBudget + AskShare, take, cancellationToken)
                : ask.Value.AskMemberAsync(replicaId, sealedRequest, answerBudget + AskShare, cancellationToken))
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Outcome(result, request, replicaId);
    }

    private ReplicaRelayOutcome Outcome(AskResult result, ReplicaRelayRequest request, string target)
    {
        ReplicaRelayAnswer? answer = null;
        if (result is { Outcome: AskOutcome.Answered, Error: null })
        {
            answer = envelope.OpenAnswer(result.Response, request.Id);
            if (answer is null)
                logger.LogError("The answer of {Target} to replica request {RequestId} ({Kind}) did not open.", LogValue.Safe(target), request.Id, request.Type);
        }
        else if (result is { Outcome: AskOutcome.Answered })
        {
            logger.LogError("Replica request {RequestId} ({Kind}) to {Target} ended with a transport error.", request.Id, request.Type, LogValue.Safe(target));
        }

        return ReplicaRelayOutcomes.FromAsk(result, answer);
    }
}
