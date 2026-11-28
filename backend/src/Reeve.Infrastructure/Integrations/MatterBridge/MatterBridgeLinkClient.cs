using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeLinkClient
{
    Task<MatterBridgeLinkReply> AskAsync(MatterBridgeCommissioningRequest request, CancellationToken cancellationToken);

    Task<MatterBridgeLinkHolder> FindHolderAsync(CancellationToken cancellationToken);
}

public sealed class MatterBridgeLinkClient(
    Lazy<IClusterAsk> ask,
    ReplicaRelayEnvelope envelope,
    ReplicaProcessIdentity identity,
    ILogger<MatterBridgeLinkClient> logger) : IMatterBridgeLinkClient
{
    public Task<MatterBridgeLinkReply> AskAsync(MatterBridgeCommissioningRequest request, CancellationToken cancellationToken) =>
        SendAsync(request, MatterBridgeLinkAsk.VerbBudget, cancellationToken);

    public async Task<MatterBridgeLinkHolder> FindHolderAsync(CancellationToken cancellationToken)
    {
        MatterBridgeLinkReply reply;
        try
        {
            reply = await SendAsync(
                new MatterBridgeCommissioningRequest(MatterBridgeLinkAsk.HolderAction), MatterBridgeLinkAsk.HolderBudget, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not ask for the Matter-bridge link holder; reporting it as undetermined.");
            return MatterBridgeLinkHolder.Undetermined;
        }

        return reply switch
        {
            { Outcome: AskOutcome.NoOwner } => MatterBridgeLinkHolder.None,
            { Outcome: AskOutcome.Answered, Answer: { Result: MatterBridgeLinkResult.NoHolder } } => MatterBridgeLinkHolder.None,
            { Outcome: AskOutcome.Answered, Answer: { Result: MatterBridgeLinkResult.Holder, HolderReplicaId: { } replicaId } } =>
                string.Equals(replicaId, identity.Local.ReplicaId, StringComparison.Ordinal)
                    ? MatterBridgeLinkHolder.Here
                    : new MatterBridgeLinkHolder(MatterBridgeHolderKind.Elsewhere, replicaId),
            _ => MatterBridgeLinkHolder.Undetermined,
        };
    }

    private async Task<MatterBridgeLinkReply> SendAsync(
        MatterBridgeCommissioningRequest request, TimeSpan budget, CancellationToken cancellationToken)
    {
        var relayRequest = new ReplicaRelayRequest(
            Guid.NewGuid(), MatterBridgeLinkAsk.Type, null, JsonSerializer.Serialize(request, MatterBridgeLinkAsk.Json));
        var result = await ask.Value.AskAsync(
            MatterBridgeLinkOwnedUnit.Key, MatterBridgeLinkOwnedUnit.Key, envelope.SealRequest(relayRequest), budget, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.Outcome != AskOutcome.Answered)
        {
            return new MatterBridgeLinkReply(result.Outcome, null);
        }

        return new MatterBridgeLinkReply(AskOutcome.Answered, Open(result, relayRequest.Id, request.Action));
    }

    private MatterBridgeLinkAnswer? Open(AskResult result, Guid requestId, string action)
    {
        if (result.Error is not null)
        {
            logger.LogError("The Matter-bridge link '{Action}' request ended with a transport error.", action);
            return null;
        }

        if (envelope.OpenAnswer(result.Response, requestId) is not { Status: ReplicaRelayStatus.Ok, Body: { } body })
        {
            logger.LogError("The Matter-bridge link '{Action}' answer failed or did not open.", action);
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MatterBridgeLinkAnswer>(body, MatterBridgeLinkAsk.Json);
        }
        catch (JsonException)
        {
            logger.LogError("The Matter-bridge link '{Action}' answer was unreadable.", action);
            return null;
        }
    }
}
