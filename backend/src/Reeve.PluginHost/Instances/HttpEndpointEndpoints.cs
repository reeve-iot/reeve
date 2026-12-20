using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class HttpEndpointEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            EndpointTargets.Handle,
            json.HttpHandleRequest,
            json.HttpResponseWire,
            async (request, _, cancellationToken) =>
            {
                var endpoint = instances.ContractOf<IHttpEndpointPlugin>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        var wire = request.Request;
                        var response = await endpoint.HandleRequestAsync(new HttpEndpointRequest(wire.Method, wire.Path, wire.Query, wire.Headers, wire.Body), token).ConfigureAwait(false);
                        return new HttpResponseWire(response.Status, response.Headers, response.Body);
                    },
                    cancellationToken).ConfigureAwait(false);
            });
    }
}
