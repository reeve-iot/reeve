using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterAdapterSessions(IServiceCollection services)
    {
        services.AddSingleton<IWorkloadCommandAwaiter, InProcessWorkloadCommandAwaiter>();

        services.AddSingleton<AdapterSessionManifestMemo>();
        services.AddScoped<IAdapterSessionPresence, AdapterSessionPresence>();
        services.AddScoped<SessionLossReader>();
        services.AddScoped<DeviceAttentionReader>();
        services.AddScoped<IPluginHealthView, PluginHealthView>();

        services.AddSingleton<WorkloadSessionRegistry>();
        services.AddSingleton<IWorkloadSessionRegistry>(sp => sp.GetRequiredService<WorkloadSessionRegistry>());
        services.AddSingleton<IWorkloadSessionTerminator>(sp => sp.GetRequiredService<WorkloadSessionRegistry>());

        services.AddSingleton<AdapterSessionExchange>();
        services.AddHostedService(sp => sp.GetRequiredService<AdapterSessionExchange>());
        services.AddSingleton<IReplicaRequestHandler<AskAdapterSessions, AdapterSessionList>>(sp => sp.GetRequiredService<AdapterSessionExchange>());
        services.AddSingleton<IReplicaRequestHandler<SendAdapterCommand, AdapterCommandAnswer>>(sp => sp.GetRequiredService<AdapterSessionExchange>());

        services.AddSingleton<IWorkloadSessionSink>(sp =>
            new MatterBridgeSessionSink(
                sp.GetRequiredService<DevicePipelineWorkloadSessionSink>(),
                sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(),
                sp.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationWorkloadLocator>(),
                sp.GetRequiredService<ILogger<MatterBridgeSessionSink>>()));
    }
}
