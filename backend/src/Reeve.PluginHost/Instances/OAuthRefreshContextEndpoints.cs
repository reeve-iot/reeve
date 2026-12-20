using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class OAuthRefreshContextEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances) =>
        handlers.Handle(
            OAuthTargets.RefreshContextRead,
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.OAuthRefreshContextAnswer,
            (request, _, _) => Task.FromResult(new OAuthRefreshContextAnswer(instances.RefreshContextOf(request.InstanceId))));
}
