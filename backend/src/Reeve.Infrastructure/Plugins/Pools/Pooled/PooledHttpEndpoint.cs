using System.Text;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledHttpEndpoint(IPooledInstance owner) : PooledPluginProxy(owner), IHttpEndpointPlugin
{
    public async Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct)
    {
        if (request.Body is { } body && Encoding.UTF8.GetByteCount(body) > PoolPayloadLimits.MaxEndpointBodyBytes)
        {
            return TooLarge();
        }

        try
        {
            var answer = await Owner.CallAsync(
                EndpointTargets.Handle,
                new HttpHandleRequest(Owner.InstanceId, new HttpRequestWire(request.Method, request.Path, request.Query, request.Headers, request.Body)),
                PoolPluginJson.Default.HttpHandleRequest,
                PoolPluginJson.Default.HttpResponseWire,
                PooledCallBudgets.HttpEndpoint,
                ct).ConfigureAwait(false);
            return new HttpEndpointResponse(answer.Status, answer.Headers, answer.Body);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.RequestTooLarge)
        {
            return TooLarge();
        }
    }

    private static HttpEndpointResponse TooLarge() => new(413, new Dictionary<string, string>(), null);
}
