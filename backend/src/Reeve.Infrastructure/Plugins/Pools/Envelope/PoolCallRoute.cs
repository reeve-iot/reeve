using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal abstract record PoolCallRoute
{
    private PoolCallRoute()
    {
    }

    public sealed record Instance(Guid InstanceId) : PoolCallRoute;

    public sealed record Scope(string Key) : PoolCallRoute;

    public static PoolCallRoute Of(PooledBinding binding) => binding.Kind switch
    {
        PooledBindingKind.Instance => new Instance(binding.SubjectId),
        PooledBindingKind.Type => new Scope(ScopeKeys.Of(binding.PluginTypeId, binding.SubjectId)),
        PooledBindingKind.Viewer => throw new InvalidOperationException("A viewer binding receives host calls and is no route into a pool."),
        _ => throw new InvalidOperationException($"The binding kind {binding.Kind} is not a known case."),
    };
}
