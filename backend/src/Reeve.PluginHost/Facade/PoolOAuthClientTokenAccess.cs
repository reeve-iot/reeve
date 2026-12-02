using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolOAuthClientTokenAccess(Guid instanceId, HostCalls calls) : IOAuthClientTokenAccess
{
    public async Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.OAuthTokensGet,
            new OAuthTokensGetRequest(instanceId, pluginInstanceId),
            PoolPluginJson.Default.OAuthTokensGetRequest,
            PoolPluginJson.Default.OAuthTokensResponse,
            ct).ConfigureAwait(false);
        return answer.Tokens;
    }
}
