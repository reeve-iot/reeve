using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPooledCopyRule : IPooledCopyRule
{
    private readonly ConcurrentDictionary<string, byte> singleCopy = new(StringComparer.OrdinalIgnoreCase);

    public static FixedPooledCopyRule Never() => new();

    public FixedPooledCopyRule SingleCopyFor(params string[] pluginTypeIds)
    {
        foreach (var pluginTypeId in pluginTypeIds)
        {
            singleCopy[pluginTypeId] = 0;
        }

        return this;
    }

    bool IPooledCopyRule.SingleCopyFor(string pluginTypeId) => singleCopy.ContainsKey(pluginTypeId);
}
