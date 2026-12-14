using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class RevealCallbackSender(
    IReplicaRequestRelay relay,
    ReplicaProcess forwarder,
    Guid callId,
    ILogger logger)
{
    private long sequence;
    private int over;

    public async Task<IReadOnlyDictionary<string, string>?> RevealAsync(string input, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref over) != 0)
        {
            throw PooledBlockFailures.RevealUnavailable();
        }

        var answer = await SendAsync(input, cancellationToken).ConfigureAwait(false);
        if (answer.Code is { } code)
        {
            throw answer.Workflow ? new PooledBlockCodedException(code, answer.Message ?? string.Empty) : new PoolCallException(code, answer.Message ?? string.Empty);
        }

        return answer.Values;
    }

    private async Task<RevealCallbackAnswer> SendAsync(string input, CancellationToken cancellationToken)
    {
        try
        {
            var payload = PoolCallbackWire.WriteRequest(new PoolCallbackRequest(
                PoolBuild.Current, forwarder.ProcessId, callId, Interlocked.Increment(ref sequence), PoolTypeForwardWire.WriteRevealRequest(new RevealCallbackRequest(input))));
            if (relay.RequestSize(PoolCallbackWire.Kind, payload, processAddressed: true) > relay.MaxPayloadBytes)
            {
                LogNotDelivered(logger, callId, "the request does not fit the relay");
                throw Ended();
            }

            var budget = PoolCallbackBudget.RevealAnswer(relay.SendOverhead);
            var outcome = await relay.SendWithoutRosterAsync(
                forwarder, PoolCallbackWire.Kind, payload, budget, PoolForwardBudget.Take(budget), cancellationToken).ConfigureAwait(false);
            return Read(outcome);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not PooledBlockCodedException)
        {
            LogNotDelivered(logger, callId, exception.GetType().Name);
            throw Ended();
        }
    }

    private RevealCallbackAnswer Read(ReplicaRelayOutcome outcome)
    {
        if (outcome is not ReplicaRelayOutcome.Answered answered)
        {
            LogNotDelivered(logger, callId, outcome.GetType().Name);
            throw Ended();
        }

        var callback = PoolCallbackWire.ReadAnswer(answered.Reply);
        if (callback.Status != PoolCallbackStatus.Ok || callback.Body is null)
        {
            LogNotDelivered(logger, callId, callback.Status);
            throw Ended();
        }

        return PoolTypeForwardWire.ReadRevealAnswer(callback.Body);
    }

    private PooledBlockCodedException Ended()
    {
        Interlocked.Exchange(ref over, 1);
        return PooledBlockFailures.RevealUnavailable();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A secret reveal of the forwarded block execute {CallId:N} was not delivered ({Reason}); this reveal and every later reveal of the execute fail.")]
    private static partial void LogNotDelivered(ILogger logger, Guid callId, string reason);
}
