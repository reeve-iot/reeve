using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledOAuthRefreshContexts
{
    public static void Set(Guid instanceId, OAuthRefreshContext context)
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
        {
            OAuthRefreshContextRegistry.Register(instanceId, context);
        }
    }

    public static void Clear(Guid instanceId)
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
        {
            OAuthRefreshContextRegistry.Remove(instanceId);
        }
    }
}

internal sealed class OAuthRefreshContextCleanup : IPooledInstanceCleanup
{
    public void Unbound(PooledBinding binding) => PooledOAuthRefreshContexts.Clear(binding.InstanceId);
}
