using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Cluster.Redis;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Tests.Shared;

public static class ClusterCaptureComposition
{
    public static IServiceCollection AddClusterCapture(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddReeveCluster(new ClusterPorts([], typeof(NoFenceSink)), options =>
        {
            options.ReplicaId = ReplicaIdResolver.Require(configuration);
            options.ConnectionString = configuration.GetConnectionString("PrimaryDatabase");
            options.ReconcileTimeout = TimeSpan.FromSeconds(15);
            options.ProxyReadTimeout = TimeSpan.FromSeconds(120);
            options.ActionTimeBudget = TimeSpan.FromSeconds(55);
        });
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IClusterMutexProvider, InProcessMutexes>();
        services.TryAddSingleton<IRedisClaims, FakeRedisClaims>();
        services.AddConfigView<DeviceState>(DeviceReconciler.Type);
        services.AddConfigView<AccessState>(AccessReconciler.Type);
        services.AddConfigView<HomeConfig>(HomeReconciler.Type);
        services.AddFeatureConfig<HomeConfig>(FeatureKeys.Home);
        services.AddConfigView<OidcConfig>(OidcReconciler.Type);
        services.AddOidcFeatureConfig(configuration);
        services.AddConfigView<StoredMediaPlaneSwitches>(MediaPlaneReconciler.Type);
        services.AddFeatureConfig<StoredMediaPlaneSwitches>(FeatureKeys.MediaPlane);
        services.AddConfigView<MatterBridgeState>(MatterBridgeReconciler.Type);
        services.AddConfigView<AppliedSnapshotState>(AppliedSnapshotReconciler.Type);
        services.AddGenerationReaders();
        services.AddConfigView<IndexesConfig>(IndexesReconciler.Type);
        services.AddFeatureConfig<IndexesConfig>(FeatureKeys.Indexes);
        services.AddConfigView<EgressAllowlistSnapshot>(EgressReconciler.Type);
        services.AddConfigView<ObjectStorageConfig>(ObjectStorageReconciler.Type);
        services.AddConfigView<UtilityMeterState>(UtilityMeterReconciler.Type);
        services.TryAddSingleton<MatterBridgeStateSignal>();
        return services.AddReeveClusterCapture();
    }

    public static IServiceCollection AddConfigChangeWriter(this IServiceCollection services)
    {
        services.TryAddSingleton(Substitute.For<IChangeLog>());
        services.TryAddScoped<IConfigChangeWriter, EfConfigChangeWriter>();
        return services;
    }

    private sealed class InProcessMutexes : IClusterMutexProvider
    {
        private readonly ConcurrentDictionary<string, object> held = new();

        public Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
        {
            var owner = new object();
            return Task.FromResult<IClusterMutex?>(held.TryAdd(key, owner) ? new Handle(held, key, owner) : null);
        }

        private sealed class Handle(ConcurrentDictionary<string, object> held, string key, object owner) : IClusterMutex
        {
            private readonly CancellationTokenSource lost = new();
            private TimeSpan remaining = TimeSpan.FromSeconds(27);

            public string Key => key;

            public string Token => "in-process";

            public CancellationToken Lost => lost.Token;

            public TimeSpan RemainingValidity
            {
                get => lost.IsCancellationRequested ? TimeSpan.Zero : remaining;
                set => remaining = value;
            }

            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost.IsCancellationRequested);

            public ValueTask DisposeAsync()
            {
                held.TryRemove(new KeyValuePair<string, object>(key, owner));
                lost.Cancel();
                return ValueTask.CompletedTask;
            }
        }
    }
}
