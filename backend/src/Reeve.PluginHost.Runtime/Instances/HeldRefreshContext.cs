using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Instances;

internal sealed class HeldRefreshContext : IOAuthRefreshContextSink
{
    private volatile OAuthRefreshContext? held;

    public OAuthRefreshContext? Held => held;

    public void Register(Guid pluginInstanceId, OAuthRefreshContext context) => held = context;

    public void Remove(Guid pluginInstanceId) => held = null;
}
