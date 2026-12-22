using Reeve.Cluster;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Cluster.Slots;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Api.ClusterHost;

internal static class ClusterHostRegistration
{
    public static IServiceCollection AddReeveClusterHost(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IHostedService, RedisStartupValidator>(
            sp => ActivatorUtilities.CreateInstance<RedisStartupValidator>(sp, TimeProvider.System));

        services.AddReeveCluster(
            new ClusterPorts([], typeof(ReeveFenceSink)),
            options => Configure(options, configuration));
        DecorateSlots(services);

        services.AddClusterMutex(configuration);

        services.AddOidcFeatureConfig(configuration);
        services.AddFeatureConfig(FeatureKeys.MediaPlane, configuration, ManagedMediaPlane.Binding);
        services.AddFeatureConfig(FeatureKeys.Egress, configuration, ManagedEgress.Binding);
        services.AddHomeFeatureConfig(configuration);
        services.AddFeatureConfig(FeatureKeys.Indexes, configuration, Reeve.Infrastructure.Repositories.ManagedIndexes.CreateBinding(configuration));
        services.AddFeatureConfig(FeatureKeys.ObjectStorage, configuration, ManagedObjectStorage.Binding);

        services.AddHostedService<ReplicaReadmissionHostedService>();

        return services;
    }

    private static void DecorateSlots(IServiceCollection services)
    {
        var original = services.Last(d => d.ServiceType == typeof(IClusterSlots));
        var create = original.ImplementationFactory
            ?? throw new InvalidOperationException("The cluster library registers IClusterSlots by factory.");
        services.Remove(original);
        services.AddSingleton<IClusterSlots>(sp => new DeadlockRetryingClusterSlots(
            (IClusterSlots)create(sp), sp.GetRequiredService<ILogger<DeadlockRetryingClusterSlots>>()));
    }

    private static void Configure(ClusterOptions options, IConfiguration configuration)
    {
        options.ReconcileTimeout = TimeSpan.FromSeconds(15);
        options.ProxyReadTimeout = TimeSpan.FromSeconds(120);
        options.ActionTimeBudget = TimeSpan.FromSeconds(55);
        configuration.GetSection(ClusterOptions.SectionName).Bind(options);
        options.ReplicaId = ReplicaIdResolver.Require(configuration);
        options.ConnectionString = ClusterConnectionString(configuration);
    }

    private static string? ClusterConnectionString(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("PrimaryDatabase");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return connectionString;
        }

        var builder = PrimaryConnectionString.Bound(configuration, connectionString);
        builder.ApplicationName = string.IsNullOrEmpty(builder.ApplicationName) ? "reeve-cluster" : builder.ApplicationName + "-cluster";
        return builder.ConnectionString;
    }
}
