using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Tests.Shared;

internal sealed class FixedBackendSilos(int count) : IBackendSilos
{
    public Task<int> CountActiveAsync(CancellationToken cancellationToken) => Task.FromResult(count);
}

internal static class FixedBackendSilosRegistration
{
    public static IServiceCollection WithFixedBackendSilos(this IServiceCollection services, int count = 1)
    {
        services.TryAddSingleton<IBackendSilos>(new FixedBackendSilos(count));
        services.TryAddSingleton<IReplicaRequests>(new FakeReplicaRequests());
        return services;
    }
}
