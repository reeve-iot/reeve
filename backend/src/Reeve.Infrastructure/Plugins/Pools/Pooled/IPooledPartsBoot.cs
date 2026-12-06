namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledPartsBoot
{
    Task RegisterBootAsync(CancellationToken cancellationToken);
}
