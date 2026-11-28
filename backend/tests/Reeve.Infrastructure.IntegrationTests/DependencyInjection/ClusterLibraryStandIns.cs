using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

internal static class ClusterLibraryStandIns
{
    public static IServiceCollection AddClusterLibraryStandIns(this IServiceCollection services)
    {
        var mutexes = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>();
        mutexes.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex?>(null));
        services.AddSingleton(mutexes);
        var phase = Substitute.For<Reeve.Cluster.IReplicaPhase>();
        services.AddSingleton(phase);
        services.AddSingleton(new Reeve.Infrastructure.Cluster.Mutex.ClusterMutexProvider(
            Substitute.For<Reeve.Cluster.IClusterSlots>(), phase, TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Cluster.ClusterOptions()),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Cluster.Mutex.ClusterMutexOptions()),
            NullLogger<Reeve.Infrastructure.Cluster.Mutex.ClusterMutex>.Instance));
        return services;
    }
}
