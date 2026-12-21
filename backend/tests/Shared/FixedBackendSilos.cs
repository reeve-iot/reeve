using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Tests.Shared;

internal sealed class FixedBackendSilos(int count) : IBackendSilos
{
    public Task<int> CountActiveAsync(CancellationToken cancellationToken) => Task.FromResult(count);
}
