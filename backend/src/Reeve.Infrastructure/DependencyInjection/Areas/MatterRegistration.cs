using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterMatterBridge(IServiceCollection services)
    {
        services.AddReplicaRequestHandler<
            Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkRequestHandler,
            Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkRequest,
            Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkAnswer>();
        services.AddHostedService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeRemotePublisher>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionChannel,
            Reeve.Infrastructure.Integrations.MatterBridge.WorkloadRegistryMatterBridgeSessionChannel>();
        services.AddKeyedSingleton<TimeProvider>("matter-bridge-reconcile", TimeProvider.System);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeStateSignal>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeDeviceReader,
            Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeDeviceReader>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeIntegrationHost>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
    }

    private static void RegisterMatterExposure(IServiceCollection services)
    {
        services.AddScoped<Reeve.Infrastructure.Persistence.IUserReferences, Reeve.Infrastructure.Persistence.UserReferences>();
        services.AddScoped<Reeve.Application.Integrations.IMatterBridgeIntegrationService, MatterBridgeIntegrationService>();
        services.AddScoped<IDeviceExposureMetadataStore, SqlDeviceExposureMetadataStore>();
    }
}
