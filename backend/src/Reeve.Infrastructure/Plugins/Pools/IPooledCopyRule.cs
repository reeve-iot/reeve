namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPooledCopyRule
{
    bool SingleCopyFor(string pluginTypeId);
}

public sealed class PooledCopyRule(IPoolAssignments assignments) : IPooledCopyRule
{
    public bool SingleCopyFor(string pluginTypeId) => assignments.PoolOf(pluginTypeId) is not null;
}
