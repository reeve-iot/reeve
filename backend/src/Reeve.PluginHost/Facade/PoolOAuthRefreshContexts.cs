using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolOAuthRefreshContexts(Guid instanceId, HostCalls calls)
{
    public void Forward(OAuthRefreshContext? context)
    {
        if (context is null)
        {
            calls.Blocking(
                HostTargets.OAuthRefreshContextClear,
                new InstanceRef(instanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty);
            return;
        }

        calls.Blocking(
            HostTargets.OAuthRefreshContextSet,
            new OAuthRefreshContextSetRequest(instanceId, context),
            PoolPluginJson.Default.OAuthRefreshContextSetRequest,
            PoolProtocolJson.Default.PoolEmpty);
    }
}
