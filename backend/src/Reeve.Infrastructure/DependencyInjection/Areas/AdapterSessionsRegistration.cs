using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using StackExchange.Redis;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterAdapterSessions(IServiceCollection services)
    {
        services.AddSingleton<IWorkloadCommandAwaiter, InProcessWorkloadCommandAwaiter>();

        services.AddSingleton<RedisWorkloadPresenceStore>(sp =>
            new RedisWorkloadPresenceStore(
                new Lazy<IConnectionMultiplexer>(() => sp.GetRequiredService<IConnectionMultiplexer>()),
                sp.GetRequiredService<ILogger<RedisWorkloadPresenceStore>>()));
        services.AddSingleton<IWorkloadPresenceStore>(sp => sp.GetRequiredService<RedisWorkloadPresenceStore>());
        services.AddSingleton<IWorkloadPresenceNotifier, WorkloadPresenceNotifier>();
        services.AddSingleton<WorkloadPresenceSweeper>();
        services.AddSingleton<AdapterSessionManifestMemo>();
        services.AddScoped<IAdapterSessionPresence, AdapterSessionPresence>();
        services.AddScoped<SessionLossReader>();
        services.AddScoped<DeviceAttentionReader>();
        services.AddScoped<IPluginHealthView, PluginHealthView>();
        services.AddScoped<IWorkloadCommandStore, EfWorkloadCommandStore>();
        services.AddSingleton<RedisWorkloadSessionRegistry>();

        services.AddSingleton<IWorkloadSessionRegistry>(sp => sp.GetRequiredService<RedisWorkloadSessionRegistry>());
        services.AddSingleton<IWorkloadSessionTerminator>(sp => sp.GetRequiredService<RedisWorkloadSessionRegistry>());
        services.AddSingleton<IWorkloadLocalSessionEvacuator>(sp => sp.GetRequiredService<RedisWorkloadSessionRegistry>());
        services.AddSingleton<IWorkloadCommandResponseHandler>(sp => sp.GetRequiredService<RedisWorkloadSessionRegistry>());

        services.AddReeveUnit<WorkloadPresenceSweepOwnedUnit>(WorkloadPresenceSweepOwnedUnit.Key, SafeModeCapability.Anywhere);

        services.AddHostedService<WorkloadSessionClusterListener>();

        services.AddHostedService<WorkloadSessionReconcileService>();

        services.AddSingleton<IWorkloadSessionSink>(sp =>
            new MatterBridgeSessionSink(
                new WorkloadCommandResponseSink(
                    sp.GetRequiredService<DevicePipelineWorkloadSessionSink>(),
                    sp.GetRequiredService<IWorkloadCommandResponseHandler>(),
                    sp.GetRequiredService<IWorkloadCommandAwaiter>(),
                    sp.GetRequiredService<ILogger<WorkloadCommandResponseSink>>()),
                sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(),
                sp.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationWorkloadLocator>(),
                sp.GetRequiredService<ILogger<MatterBridgeSessionSink>>()));
    }
}
