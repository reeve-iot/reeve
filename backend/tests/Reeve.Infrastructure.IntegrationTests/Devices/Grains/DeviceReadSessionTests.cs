using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceReadSessionTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private const string Version = "1.0.0";
    private const string WorkloadId = "adapter";
    private const string SessionHealth = "adapter-session";
    private const string ContainerHealth = "container";

    private readonly List<DeployedWorkload> workloads = [];
    private readonly List<InstalledGroup> groups = [];
    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadGroupRepository groupRows = Substitute.For<IWorkloadGroupRepository>();
    private readonly IWorkloadSessionRegistry sessions = Substitute.For<IWorkloadSessionRegistry>();
    private readonly AdapterSessionManifestMemo memo = new();
    private readonly SettableConfigView<DeploymentState> deployments = new(DeploymentStates.Of());

    [Fact]
    public async Task A_device_is_marked_only_when_its_own_plugins_adapter_has_no_connection()
    {
        var userId = await world.SeedMemberAsync();
        var lost = await AddPluginAsync(SessionHealth, connected: false);
        var connected = await AddPluginAsync(SessionHealth, connected: true);
        var containerOnly = await AddPluginAsync(ContainerHealth, connected: false);
        var withoutContainer = await world.SeedAsync(TestLamps.Light(brightness: 10));

        var listed = await ReadAsync((devices, _) => devices.GetTypedDevicesAsync(userId));

        listed.Single(device => device.Id == lost.DeviceId).Freshness.Should().Be("stale");
        listed.Single(device => device.Id == connected.DeviceId).Freshness.Should().Be("fresh");
        listed.Single(device => device.Id == containerOnly.DeviceId).Freshness.Should().Be("fresh");
        listed.Single(device => device.Id == withoutContainer.DeviceId).Freshness.Should().Be("fresh");
    }

    [Fact]
    public async Task The_cost_of_reading_devices_does_not_grow_with_the_number_of_plugins_with_containers()
    {
        var userId = await world.SeedMemberAsync();
        var first = await AddPluginAsync(SessionHealth, connected: true);
        var one = await CostsAsync(userId, first, [first.DeviceId]);
        var added = new List<SeededDevice>();
        for (var index = 0; index < 4; index++)
        {
            added.Add(await AddPluginAsync(SessionHealth, connected: index % 2 == 0));
        }

        var several = await CostsAsync(userId, first, [first.DeviceId, .. added.Select(device => device.DeviceId)]);

        several.Should().Be(one);
        one.List.Should().BeLessThanOrEqualTo(9);
        rows.ReceivedCalls().Should().BeEmpty();
        groupRows.ReceivedCalls().Should().BeEmpty();
    }

    private sealed record ReadCosts(int List, int Detail, int Batch, int PhysicalList, int PhysicalDetail);

    private async Task<ReadCosts> CostsAsync(Guid userId, SeededDevice detailed, Guid[] batch)
    {
        await ReadAsync((devices, _) => devices.GetTypedDevicesAsync(userId));
        return new ReadCosts(
            await CostAsync((devices, _) => devices.GetTypedDevicesAsync(userId)),
            await CostAsync((devices, _) => devices.GetTypedDeviceAsync(userId, detailed.DeviceId)),
            await CostAsync((devices, _) => devices.GetTypedDevicesBulkAsync(userId, batch)),
            await CostAsync((_, physical) => physical.GetPhysicalDevicesAsync(userId)),
            await CostAsync((_, physical) => physical.GetPhysicalDeviceAsync(userId, detailed.SourceId)));
    }

    private async Task<int> CostAsync<T>(Func<DeviceService, PhysicalDeviceService, Task<T>> read)
    {
        var cost = 0;
        await ReadAsync(async (devices, physical) =>
        {
            var before = world.Commands.Count;
            var result = await read(devices, physical);
            cost = world.Commands.Count - before;
            return result;
        });
        return cost;
    }

    private async Task<T> ReadAsync<T>(Func<DeviceService, PhysicalDeviceService, Task<T>> read)
    {
        await using var provider = world.Services(world.States);
        await using var database = world.Database();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authorization = world.Authorization(database);
        var accessContexts = new DeviceAccessContextProvider(
            AccessViews.Of(AccessViews.Read(database)), authorization, accessor, HomeConfigs.Default,
            NullLogger<DeviceAccessContextProvider>.Instance);
        var sessionLoss = SessionLoss(provider.GetRequiredService<IServiceScopeFactory>());
        var plugins = new FakePluginConfigView();
        plugins.Publish(PluginViews.Over(database).Current.Instances);
        var devices = new DeviceService(
            database,
            world.Clock,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IDeviceRealtimeNotifier>(),
            TestDomainMetrics.Create(),
            world.CommandLog,
            authorizationService: authorization,
            currentUserAccessor: accessor,
            accessContexts: accessContexts,
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: NullLogger<DeviceService>.Instance,
            sessionLoss: sessionLoss,
            liveStates: world.States,
            pluginConfig: plugins);
        var physical = new PhysicalDeviceService(
            database, world.Clock, accessor, authorization, accessContexts,
            Substitute.For<IPluginInstanceManager>(), sessionLoss, world.States, plugins);
        return await read(devices, physical);
    }

    private SessionLossReader SessionLoss(IServiceScopeFactory scopes)
    {
        var manifests = new ReeveWorkloadModuleManifestSource(
            Substitute.For<IPluginReleaseManifests>(),
            new EfPluginInstallationRecords(scopes),
            new WorkloadManifestParseMemo(),
            NullLogger<ReeveWorkloadModuleManifestSource>.Instance);
        var presence = new AdapterSessionPresence(
            rows, groupRows, manifests, sessions, memo, NullLogger<AdapterSessionPresence>.Instance);
        return new SessionLossReader(presence, deployments, NullLogger<SessionLossReader>.Instance);
    }

    private async Task<SeededDevice> AddPluginAsync(string health, bool connected)
    {
        var pluginInstanceId = Guid.NewGuid();
        var typeId = $"acme.{pluginInstanceId:N}";
        var repositoryId = Guid.NewGuid();
        var userId = await world.SeedMemberAsync();
        await using (var database = world.Database())
        {
            database.SeedPluginInstance(pluginInstanceId, typeId);
            var installation = new PluginInstallation(repositoryId, typeId, Version, userId, DeviceRows.Start);
            installation.SetArtifactSnapshot(new string('b', 64), Manifest(typeId, health));
            database.PluginInstallations.Add(installation);
            await database.SaveChangesAsync();
        }

        var row = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, typeId, WorkloadId, DeviceRows.Start);
        workloads.Add(row.Deployed());
        groups.Add(new InstalledGroup(typeId, repositoryId.ToString("D"), Version));
        deployments.Set(DeploymentStates.Of(workloads: workloads, groups: groups));
        sessions.LocateAsync(row.Id, Arg.Any<CancellationToken>())
            .Returns(connected ? new AdapterSessionLocation.Here() : new AdapterSessionLocation.Nowhere());
        return await world.SeedAsync(TestLamps.Light(brightness: 10), pluginInstanceId: pluginInstanceId);
    }

    private static string Manifest(string typeId, string health) => $$"""
    {
      "pluginTypeId": "{{typeId}}",
      "version": "{{Version}}",
      "displayName": "Acme",
      "dllAssetName": "Acme.dll",
      "sha256": "{{new string('a', 64)}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "{{WorkloadId}}",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/acme/adapter", "digest": "sha256:{{new string('0', 64)}}" },
            "kind": "single-node",
            "health": { "mode": "{{health}}" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;
}
