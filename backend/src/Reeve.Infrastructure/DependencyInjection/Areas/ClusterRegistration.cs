using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterReplicaRoster(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Application.ReplicaStatus.IReplicaRosterReader, Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaRosterReader>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.IPoolAlertFacts>(sp => new Reeve.Infrastructure.Plugins.Pools.PoolAlertFactsReader(
            sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Supervision.PooledProxies>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Reeve.Application.ReplicaStatus.ReplicaLivenessStamper>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.ReplicaBootStatePruner>();
        services.TryAddSingleton<HeldUnitKinds>();
    }

    private static void RegisterRedis(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<RedisOptions>()
            .Bind(configuration.GetSection(RedisOptions.SectionName))
            .ValidateAnnotations<RedisOptions, RedisOptionsAnnotationsValidator>(RedisOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RedisOptions>, RedisOptionsValidator>();
        services.AddSingleton<IValidateOptions<RedisOptions>, RedisStartupWaitValidator>();

        services.AddSingleton<IConnectionMultiplexer>(sp =>
            ReeveRedisConfiguration.Connect(sp.GetRequiredService<IOptions<RedisOptions>>().Value.ConnectionString));
        services.AddSingleton<RedisHealthCheck>();
    }

    private static void RegisterReplicaRequests(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<Reeve.Infrastructure.Cluster.ReplicaProcessIdentity>();
        services.AddSingleton<Reeve.Infrastructure.Cluster.Ask.ReplicaRelayEnvelope>();
        services.AddSingleton<Reeve.Infrastructure.Cluster.Ask.ReeveMemberAskDispatcher>();
        services.AddClusterMemberAskHandler<Reeve.Infrastructure.Cluster.Ask.ReeveMemberAskDispatcher>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Cluster.ClusterAskReplicaRequestRelay>(
            sp, new Lazy<Reeve.Cluster.IClusterAsk>(() => sp.GetRequiredService<Reeve.Cluster.IClusterAsk>()), TimeProvider.System));
        services.AddSingleton<IReplicaRequestRelay>(sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.ClusterAskReplicaRequestRelay>());

        services.AddSingleton<Reeve.Infrastructure.Cluster.ReplicaEligibility>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.IReplicaIdConflictReporter, Reeve.Infrastructure.Cluster.ReplicaIdConflictReporter>();
        services.AddSingleton<Reeve.Infrastructure.Cluster.ReplicaIdConflictAlertReconciler>();
        services.AddReeveJob<Reeve.Infrastructure.Cluster.ReplicaIdConflictAlertJob>(Reeve.Infrastructure.Cluster.ReplicaIdConflictAlertJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<IHostBuildConsensus, Reeve.Infrastructure.Cluster.HostBuildConsensus>();
        services.AddCoordinationOptions(configuration);

        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Cluster.ReplicaIdConflictCheckHostedService>(
            sp, TimeProvider.System));
    }

    public static IServiceCollection AddCoordinationOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(configuration);
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Reeve.Infrastructure.Cluster.CoordinationOptions>,
            Reeve.Infrastructure.Cluster.CoordinationOptionsValidator>();
        services.AddOptions<Reeve.Infrastructure.Cluster.CoordinationOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Cluster.CoordinationOptions.SectionName))
            .ValidateOnStart();
        return services;
    }

    internal static void RefuseAReplicaIdNoColumnHolds(string replicaId)
    {
        const int width = ReeveWorkflow.EntityFrameworkCore.WorkflowHostDefaultsOptions.ReplicaIdColumnWidth;
        if (replicaId.Length <= width)
            return;

        throw new InvalidOperationException(
            $"The workflow engine's replica id is {replicaId.Length} characters long, and the workflow store's "
            + $"owned_by_replica_id column holds {width}: shorten {ReplicaIdResolver.EnvironmentKey}, or "
            + $"{ReplicaIdResolver.WorkflowKey} when {ReplicaIdResolver.EnvironmentKey} is unset. "
            + "A longer one fails every one of those writes once a run is under way.");
    }

    internal static IServiceCollection AddClusterBus(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddMetrics();
        services.TryAddSingleton<Reeve.Application.Telemetry.DomainMetrics>();
        services.AddOptions<Reeve.Infrastructure.Configuration.WorkflowOptions>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.RedisClusterBus>(sp =>
            new Reeve.Infrastructure.Cluster.RedisClusterBus(
                redis: sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(),
                replicaIdentity: sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
                metrics: sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
                logger: sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cluster.RedisClusterBus>>()));
        services.AddSingleton<Reeve.Application.Abstractions.IClusterBus>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.RedisClusterBus>());
        services.AddSingleton(sp => new Lazy<Reeve.Application.Abstractions.IClusterBus>(
            () => sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>()));
        services.AddHostedService<Reeve.Infrastructure.Cluster.RedisClusterBusLifetime>();
        return services;
    }
}
