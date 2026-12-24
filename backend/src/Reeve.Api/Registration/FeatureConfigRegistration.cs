using Reeve.Application.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;

namespace Reeve.Api.Registration;

internal static class FeatureConfigRegistration
{
    public static IServiceCollection AddReeveFeatureConfigs(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOidcFeatureConfig(configuration);
        services.AddFeatureConfig(FeatureKeys.MediaPlane, configuration, ManagedMediaPlane.Binding);
        services.AddFeatureConfig(FeatureKeys.Egress, configuration, ManagedEgress.Binding);
        services.AddHomeFeatureConfig(configuration);
        services.AddFeatureConfig(FeatureKeys.Indexes, configuration, ManagedIndexes.CreateBinding(configuration));
        services.AddFeatureConfig(FeatureKeys.ObjectStorage, configuration, ManagedObjectStorage.Binding);
        return services;
    }
}
