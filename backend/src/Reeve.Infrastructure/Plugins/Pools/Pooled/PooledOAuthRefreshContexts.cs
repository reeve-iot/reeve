using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledOAuthRefreshContexts
{
    private static readonly System.Threading.Lock Gate = new();

    [SingleNodeState("The binding of this process that set the OAuth refresh context of each instance. A peer replica sets the refresh contexts of the instances bound to its own pools, and a restarted process starts with none and receives each context again when the instance's plugin sets it on its new binding.")]
    private static readonly Dictionary<Guid, Guid> Owners = [];

    public static void Set(PooledBindings bindings, PooledBinding binding, OAuthRefreshContext context)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(bindings.Find(binding.BindingId, binding.ReplicaId), binding))
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {binding.SubjectId:N} is not bound to this pool replica.");
            }

            using (PluginOAuthRefreshContexts.EnterOwnerScope(binding.SubjectId))
            {
                OAuthRefreshContextRegistry.Register(binding.SubjectId, context);
            }

            Owners[binding.SubjectId] = binding.BindingId;
        }
    }

    public static void Clear(PooledBinding binding)
    {
        lock (Gate)
        {
            if (!Owners.TryGetValue(binding.SubjectId, out var owner) || owner != binding.BindingId)
            {
                return;
            }

            Owners.Remove(binding.SubjectId);
            using (PluginOAuthRefreshContexts.EnterOwnerScope(binding.SubjectId))
            {
                OAuthRefreshContextRegistry.Remove(binding.SubjectId);
            }
        }
    }
}

internal sealed class OAuthRefreshContextCleanup : IPooledBindingCleanup
{
    public void Unbound(PooledBinding binding)
    {
        if (binding.Kind == PooledBindingKind.Instance)
        {
            PooledOAuthRefreshContexts.Clear(binding);
        }
    }
}
