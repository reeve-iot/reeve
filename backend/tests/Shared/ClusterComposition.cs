using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Tests.Shared;

public static class ClusterComposition
{
    public static IServiceCollection AddClusterServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddFeatureConfig<HomeConfig>(FeatureKeys.Home);
        services.AddOidcFeatureConfig(configuration);
        services.AddFeatureConfig<StoredMediaPlaneSwitches>(FeatureKeys.MediaPlane);
        services.AddFeatureConfig<IndexesConfig>(FeatureKeys.Indexes);
        services.TryAddSingleton<MatterBridgeStateSignal>();
        return services;
    }
}
