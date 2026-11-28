using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Cluster.Mutex;

public static class ClusterMutexServiceCollectionExtensions
{
    public static IServiceCollection AddClusterMutex(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ClusterMutexOptions>().Bind(configuration.GetSection(ClusterMutexOptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterMutexOptions>, ClusterMutexOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ClusterMutexProvider>();
        services.TryAddSingleton<IClusterMutexProvider>(sp => sp.GetRequiredService<ClusterMutexProvider>());
        return services;
    }
}
