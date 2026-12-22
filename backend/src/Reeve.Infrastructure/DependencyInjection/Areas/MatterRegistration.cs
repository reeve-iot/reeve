using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterMatterRelays(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Cluster.MatterBridgeInboundFrameRelay>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeInboundFrameRelay>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.MatterBridgeInboundFrameRelay>());
        services.AddSingleton<Reeve.Infrastructure.Cluster.MatterBridgeLiveStateRelay>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLiveStateRelay>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.MatterBridgeLiveStateRelay>());
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeButtonPressRelay,
            Reeve.Infrastructure.Cluster.MatterBridgeButtonPressRelay>();
        services.AddHostedService<Reeve.Infrastructure.Cluster.MatterBridgeLiveStateForwarder>();

        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLinkClient>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkClient>(
                sp, new Lazy<Reeve.Cluster.IClusterAsk>(() => sp.GetRequiredService<Reeve.Cluster.IClusterAsk>())));
    }

    private static void RegisterMatterBridge(IServiceCollection services)
    {
        services.AddReeveTenureUnit<Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLinkGate>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit>());
        services.AddClusterAskHandler<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkAskHandler>(
            Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit.Key);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionChannel,
            Reeve.Infrastructure.Integrations.MatterBridge.WorkloadRegistryMatterBridgeSessionChannel>();
        services.AddKeyedSingleton<TimeProvider>("matter-bridge-reconcile", TimeProvider.System);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeStateSignal>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLiveStateReader,
            Reeve.Infrastructure.Integrations.MatterBridge.EfMatterBridgeLiveStateReader>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeIntegrationHost>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
    }

    private static void RegisterMatterExposure(IServiceCollection services)
    {
        services.AddScoped<Reeve.Application.Integrations.IMatterBridgeIntegrationService, MatterBridgeIntegrationService>();
        services.AddScoped<IDeviceExposureMetadataStore, SqlDeviceExposureMetadataStore>();
    }
}
