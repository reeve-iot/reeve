using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Instances;

internal sealed class ForwardingRefreshContextSink(Action<OAuthRefreshContext?> forward) : IOAuthRefreshContextSink
{
    public void Register(Guid pluginInstanceId, OAuthRefreshContext context) => forward(context);

    public void Remove(Guid pluginInstanceId) => forward(null);
}
