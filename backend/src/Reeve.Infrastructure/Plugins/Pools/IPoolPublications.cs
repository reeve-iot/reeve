namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolPublications
{
    IReadOnlyList<PoolReplica> Published { get; }

    IDisposable Observe(Action<PoolReplica> published);
}
