namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostRule
{
    bool Holds(string poolId);
}
