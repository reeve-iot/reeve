using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class DiscoveryEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            DiscoveryTargets.Discover,
            json.InstanceRef,
            json.Candidates,
            async (request, _, cancellationToken) =>
            {
                var provider = instances.ContractOf<IDiscoveryProvider>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        var found = await provider.DiscoverAsync(token).ConfigureAwait(false);
                        return new Candidates([.. found.Select(candidate => new CandidateWire(
                            candidate.Type,
                            candidate.Identifier,
                            candidate.SuggestedPluginTypeId,
                            CarriedValues.ToElements(candidate.Metadata, "candidate metadata value")))]);
                    },
                    cancellationToken).ConfigureAwait(false);
            });
    }
}
