using Microsoft.Extensions.DependencyInjection;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Docker;

namespace Reeve.Infrastructure.Workloads;

public static class ClusteredWorkloadProviders
{
    public static IServiceCollection RemoveDockerAutoDetect(this IServiceCollection services)
    {
        var dockerAssembly = typeof(DockerProvider).Assembly;
        foreach (var descriptor in services
                     .Where(d => d.ServiceType == typeof(IWorkloadProviderAutoDetect)
                         && d.ImplementationType?.Assembly == dockerAssembly)
                     .ToList())
        {
            services.Remove(descriptor);
        }

        return services;
    }
}
