using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledOAuthRefreshContexts
{
    private static readonly object Gate = new();

    private static readonly Dictionary<Guid, Guid> Owners = [];

    public static void Set(PooledInstances instances, PooledBinding binding, OAuthRefreshContext context)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(instances.Find(binding.InstanceId, binding.ReplicaId), binding))
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {binding.InstanceId:N} is not bound to this pool replica.");
            }

            using (PluginOAuthRefreshContexts.EnterOwnerScope(binding.InstanceId))
            {
                OAuthRefreshContextRegistry.Register(binding.InstanceId, context);
            }

            Owners[binding.InstanceId] = binding.BindingId;
        }
    }

    public static void Clear(PooledBinding binding)
    {
        lock (Gate)
        {
            if (!Owners.TryGetValue(binding.InstanceId, out var owner) || owner != binding.BindingId)
            {
                return;
            }

            Owners.Remove(binding.InstanceId);
            using (PluginOAuthRefreshContexts.EnterOwnerScope(binding.InstanceId))
            {
                OAuthRefreshContextRegistry.Remove(binding.InstanceId);
            }
        }
    }
}

internal sealed class OAuthRefreshContextCleanup : IPooledInstanceCleanup
{
    public void Unbound(PooledBinding binding) => PooledOAuthRefreshContexts.Clear(binding);
}
