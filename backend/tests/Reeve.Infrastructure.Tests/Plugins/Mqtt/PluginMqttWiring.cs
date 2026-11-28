using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

internal static class PluginMqttWiring
{
    public static IReadOnlyDictionary<Type, object> WireMqttOutbound(PluginEgressScope egress, Reeve.Infrastructure.Tests.Security.TestAllowlist? allowlist = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            replica,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
                allowlistProvider: Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.FromOptions(allowlist ?? new Reeve.Infrastructure.Tests.Security.TestAllowlist())),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions()));
        return wiring.Wire(
            [PluginPermissions.MqttOutbound], PluginDeviceTypeScope.AllTypes, egress,
            new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), RepositoryId: Guid.NewGuid(),
                PluginTypeId: "p.type", Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(),
                Logger: NullLogger.Instance));
    }
}
