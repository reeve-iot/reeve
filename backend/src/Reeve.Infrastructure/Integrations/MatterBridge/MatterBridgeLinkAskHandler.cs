using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Persistence;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class MatterBridgeLinkAskHandler(
    IMatterBridgeIntegrationHost host,
    ReplicaProcessIdentity identity,
    ReplicaRelayEnvelope envelope,
    ILogger<MatterBridgeLinkAskHandler> logger) : IAskHandler
{
    public async Task<ReadOnlyMemory<byte>> HandleAsync(AskRequest request, CancellationToken cancellationToken)
    {
        if (envelope.OpenRequest(request.Payload) is not { } opened)
        {
            logger.LogWarning("A Matter-bridge link request did not open with this replica's key ring.");
            return Failed(Guid.Empty);
        }

        try
        {
            var action = JsonSerializer.Deserialize<MatterBridgeCommissioningRequest>(opened.Body, MatterBridgeLinkAsk.Json)
                ?? throw new JsonException("Empty Matter-bridge link request.");
            var answer = action.Action == MatterBridgeLinkAsk.HolderAction
                ? Holder()
                : await RunVerbAsync(action, request.Owner, cancellationToken).ConfigureAwait(false);
            return Seal(opened.Id, ReplicaRelayStatus.Ok, answer);
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Matter-bridge link request {RequestId} was cancelled.", opened.Id);
                throw;
            }

            logger.LogError(ex, "Matter-bridge link request {RequestId} failed on this process.", opened.Id);
            return Failed(opened.Id);
        }
    }

    private MatterBridgeLinkAnswer Holder() =>
        host.LinkRunning
            ? new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Holder, HolderReplicaId: identity.Local.ReplicaId)
            : new MatterBridgeLinkAnswer(MatterBridgeLinkResult.NoHolder);

    private async Task<MatterBridgeLinkAnswer> RunVerbAsync(
        MatterBridgeCommissioningRequest action, OwnedContext? owner, CancellationToken cancellationToken)
    {
        if (owner is null)
        {
            throw new InvalidOperationException("A keyed request carried no tenure.");
        }

        try
        {
            owner.EnsureOwner();
        }
        catch (OwnershipLostException)
        {
            return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.NotOwner);
        }

        try
        {
            var state = action.Action switch
            {
                "open-window" => await host.OpenCommissioningWindowAsync(cancellationToken).ConfigureAwait(false),
                "rotate" => await host.RotatePairingCodeAsync(cancellationToken).ConfigureAwait(false),
                "remove-fabric" when action.FabricIndex is int index => await RemoveAsync(index, cancellationToken).ConfigureAwait(false),
                "resync" => await ResyncAsync(cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unsupported Matter-bridge link action '{action.Action}'."),
            };
            return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed, state);
        }
        catch (OwnershipLostException)
        {
            return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Unconfirmed);
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
            return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.NotConnected);
        }
        catch (MatterBridgeCommandUnconfirmedException)
        {
            return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Unconfirmed);
        }
    }

    private async Task<MatterBridgeCommissioningState?> RemoveAsync(int fabricIndex, CancellationToken cancellationToken)
    {
        await host.RemoveFabricAsync(fabricIndex, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private async Task<MatterBridgeCommissioningState?> ResyncAsync(CancellationToken cancellationToken)
    {
        await host.ResyncExposureAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    private ReadOnlyMemory<byte> Failed(Guid requestId)
    {
        try
        {
            return Seal(requestId, ReplicaRelayStatus.Failed, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The failed answer to Matter-bridge link request {RequestId} could not be sealed.", requestId);
            return ReadOnlyMemory<byte>.Empty;
        }
    }

    private ReadOnlyMemory<byte> Seal(Guid requestId, ReplicaRelayStatus status, MatterBridgeLinkAnswer? answer) =>
        envelope.SealAnswer(new ReplicaRelayAnswer(
            requestId, status, answer is null ? null : JsonSerializer.Serialize(answer, MatterBridgeLinkAsk.Json)));
}
