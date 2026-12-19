using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class SessionTypeScopes(IPooledScopes inner) : ITypeScopes
{
    public Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken) =>
        inner.OpenAsync(request, cancellationToken);
}
