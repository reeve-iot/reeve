using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceMetadataHostViewTests
{
    private static readonly Guid DeviceId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid PluginInstance = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly DateTimeOffset At = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);

    private const string WrappedAndExposed = """{"$document":[1,2],"isExposed":true,"matterBridgeName":"Korytarz"}""";

    private static async Task<ServiceProvider> SeedAsync(string blob)
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(DeviceId, PluginInstance, JsonDocument.Parse(blob), At));
        await db.SaveChangesAsync();
        return provider;
    }

    private static IPluginDeviceMetadata MetadataFor(ServiceProvider provider, Guid instanceId)
    {
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            OwnershipOfTheSeededDevice(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>(),
            new OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
        var context = new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, instanceId, true, RepositoryId: Guid.NewGuid(),
            PluginTypeId: "p.type", Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);
        var bag = wiring.Wire([PluginPermissions.DevicesRead], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, context);
        return ((IDeviceReadAccess)bag[typeof(IDeviceReadAccess)]).DeviceMetadata;
    }

    private static PluginDeviceOwnershipIndex OwnershipOfTheSeededDevice()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("lamp-1", new OwnedDevice(PluginInstance, DeviceId, "light"));
        return index;
    }

    [Fact]
    public async Task The_bridge_gate_sees_the_exposure_flag_and_name_beside_a_wrapped_plugin_document()
    {
        await using var provider = await SeedAsync(WrappedAndExposed);
        var bridge = MetadataFor(provider, MatterBridgeWellKnownIds.MatterBridge);

        var all = await bridge.GetAllAsync(CancellationToken.None);

        MatterBridgeStateLoader.ExposureOf(all.GetValueOrDefault(DeviceId)).Should().NotBeNull();
        all[DeviceId]!.RootElement.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        using var one = await bridge.GetAsync(DeviceId, CancellationToken.None);
        one!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_plugin_reads_its_own_document_back_even_when_the_owner_exposed_the_device()
    {
        await using var provider = await SeedAsync(WrappedAndExposed);
        var plugin = MetadataFor(provider, PluginInstance);

        using var read = await plugin.GetAsync(DeviceId, CancellationToken.None);

        read!.RootElement.GetRawText().Should().Be("[1,2]");
        var all = await plugin.GetAllAsync(CancellationToken.None);
        all[DeviceId]!.RootElement.GetRawText().Should().Be("[1,2]");
    }

    [Fact]
    public async Task The_bridge_gate_sees_an_ordinary_object_blob_the_same_either_way()
    {
        await using var provider = await SeedAsync("""{"zone":"hall","isExposed":true}""");

        var bridge = await MetadataFor(provider, MatterBridgeWellKnownIds.MatterBridge).GetAllAsync(CancellationToken.None);
        var plugin = await MetadataFor(provider, PluginInstance).GetAllAsync(CancellationToken.None);

        MatterBridgeStateLoader.ExposureOf(bridge.GetValueOrDefault(DeviceId)).Should().NotBeNull();
        MatterBridgeStateLoader.ExposureOf(plugin.GetValueOrDefault(DeviceId)).Should().NotBeNull();
    }
}
