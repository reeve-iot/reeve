using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class SessionPoolTypeReleases(IPooledScopes inner) : IPoolTypeReleases
{
    public Task ReleaseEverywhereAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        inner.ReleaseTypeAsync(pluginTypeId, cancellationToken);

    public Task ReleaseOutsideAssignedPoolAsync(IEnumerable<string> pluginTypeIds, CancellationToken cancellationToken) => Task.CompletedTask;
}
