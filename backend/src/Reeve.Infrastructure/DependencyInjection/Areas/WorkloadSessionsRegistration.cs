using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterObservationReplicationMode(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode,
            Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReplicationMode>();
    }

    private static void RegisterWorkloadObservation(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Application.Telemetry.ObservationMetrics>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationRedisConnection>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationRedisConnection>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationDispatchGate>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationOptInResolver,
            Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationOptInResolver>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
            sp.GetRequiredService<Reeve.Cluster.IClusterStatus>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>>(),
            sp.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping ?? default));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions(
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationAppendHints(
            sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationAppendHints>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationSessionFactory>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSessionFactory(
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
                sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILoggerFactory>(),
                () => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReplicationServices(
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationDispatchGate>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationOptInResolver>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaders>(),
                    sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationAppendHints>())));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationFollowSet(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IPluginDataFrameRouter>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationOptInResolver>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationDispatchGate>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationFollowSet>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaders>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaderViews>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>());
        services.AddSingleton(sp => new Reeve.Infrastructure.HealthChecks.ObservationReplicationHealthCheck(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationViews(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
                () => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaderViews>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationViews>>(),
                pluginInstanceId => sp.GetRequiredService<IPluginInstanceManager>().IsSingleCopy(pluginInstanceId)));
        services.AddScoped<Reeve.Application.Workloads.IWorkloadObservationDiagnostics>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationDiagnostics(
                sp.GetRequiredService<ReeveDbContext>(),
                sp.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>()));
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>());
    }

    private static void RegisterWorkloadSessions(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadHandshakeRateLimiter, Reeve.Infrastructure.Workloads.Gateway.WorkloadHandshakeRateLimiter>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.WorkloadRegistrationFence>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadRegistrationFence>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadRegistrationFence>());

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadCommandAwaiter,
            Reeve.Infrastructure.Workloads.Gateway.InProcessWorkloadCommandAwaiter>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore(
                new Lazy<StackExchange.Redis.IConnectionMultiplexer>(
                    () => sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadPresenceStore>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadPresenceNotifier,
            Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceNotifier>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceSweeper>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.AdapterSessionManifestMemo>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Gateway.IAdapterSessionPresence, Reeve.Infrastructure.Workloads.Gateway.AdapterSessionPresence>();
        services.AddScoped<Reeve.Infrastructure.Devices.SessionLossReader>();
        services.AddScoped<Reeve.Infrastructure.Devices.DeviceAttentionReader>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IPluginHealthView, Reeve.Infrastructure.Plugins.PluginHealthView>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Gateway.Cluster.IPluginInstanceRoster, Reeve.Infrastructure.Workloads.Gateway.Cluster.EfPluginInstanceRoster>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.ISessionOutagePass, Reeve.Infrastructure.Workloads.Gateway.Cluster.SessionOutagePass>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadCommandStore,
            Reeve.Infrastructure.Workloads.Gateway.Cluster.EfWorkloadCommandStore>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionTerminator>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadLocalSessionEvacuator>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());

        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginReloadGuard,
            Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionReloadGuard>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadCommandResponseHandler>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());

        services.AddReeveUnit<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceSweepOwnedUnit>(
            Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceSweepOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSweeper>();
        services.AddReeveUnit<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSweepOwnedUnit>(
            Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSweepOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddHostedService<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadSessionClusterListener>();

        services.AddHostedService<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadSessionReconcileService>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.WorkloadDeviceIngestionResolver>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDeviceIngestionResolver>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadDeviceIngestionResolver>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.LoggingWorkloadSessionSink>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IPluginDataFrameRouter, Reeve.Infrastructure.Workloads.Gateway.PluginDataFrameRouter>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.DevicePipelineWorkloadSessionSink>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionSink>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.MatterBridgeSessionSink(
                new Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadCommandResponseSink(
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.DevicePipelineWorkloadSessionSink>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadCommandResponseHandler>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadCommandAwaiter>(),
                    sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadCommandResponseSink>>()),
                sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(),
                sp.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationWorkloadLocator>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.MatterBridgeSessionSink>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.KnownWorkloadInstanceIds>();
        services.AddSingleton<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner,
            Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsPruner>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsStore>();
        services.AddSingleton<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsRecorder>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsStore>());
        services.AddSingleton<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsReader>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsStore>());
    }
}
