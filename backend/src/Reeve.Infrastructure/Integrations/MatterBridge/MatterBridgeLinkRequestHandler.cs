using Reeve.Application.Integrations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class MatterBridgeLinkRequestHandler(IMatterBridgeIntegrationHost host)
    : IReplicaRequestHandler<MatterBridgeLinkRequest, MatterBridgeLinkAnswer>
{
    public async Task<MatterBridgeLinkAnswer> HandleAsync(MatterBridgeLinkRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            switch (request.Verb)
            {
                case MatterBridgeLinkVerb.OpenWindow:
                    return new MatterBridgeLinkAnswer(
                        MatterBridgeLinkResult.Confirmed, await host.OpenCommissioningWindowAsync(ct).ConfigureAwait(false));
                case MatterBridgeLinkVerb.RotateCode:
                    return new MatterBridgeLinkAnswer(
                        MatterBridgeLinkResult.Confirmed, await host.RotatePairingCodeAsync(ct).ConfigureAwait(false));
                case MatterBridgeLinkVerb.RemoveFabric:
                    await host.RemoveFabricAsync(request.FabricIndex, ct).ConfigureAwait(false);
                    return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed);
                case MatterBridgeLinkVerb.Rebuild:
                    await host.ResyncExposureAsync(ct).ConfigureAwait(false);
                    return new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed);
                default:
                    throw new ArgumentOutOfRangeException(nameof(request), request.Verb, "Unknown Matter bridge link action.");
            }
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
}
