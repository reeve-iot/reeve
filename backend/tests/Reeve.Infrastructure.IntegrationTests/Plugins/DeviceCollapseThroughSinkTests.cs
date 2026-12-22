using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class DeviceCollapseThroughSinkTests
{
    public DeviceCollapseThroughSinkTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 7, 22, 8, 0, 0, TimeSpan.Zero);

    private static DiscoveredLightDevice Plug(string sourceId) =>
        new(sourceId, sourceId, null, new DiscoveredToggleFeature("state", "On", true));

    private static DiscoveredOutletDevice Strip(string sourceId, params SourceChannelReplacement[] replacements) =>
        new DiscoveredOutletDevice(sourceId, "Strip", null,
            Channels: [new DiscoveredSwitchChannel(0, "Left", "state_l1", true), new DiscoveredSwitchChannel(1, "Right", "state_l2", true)])
        { Replacements = replacements };

    [Fact]
    public async Task A_strip_that_replaces_two_plugs_takes_over_their_scene_actions_and_retires_them()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var provider = CreateProvider(db, clock);
        var instanceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        db.SeedUser(userId);
        db.SaveAll();
        await using var sink = CreateSink(provider, instanceId, clock);
        await sink.DeviceDiscoveredAsync(Plug("plug-a"), CancellationToken.None);
        await sink.DeviceDiscoveredAsync(Plug("plug-b"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var plugA = await db.LogicalDevices.SingleAsync(device => device.Sources.Any(source => source.ExternalId == "plug-a"));
        var plugB = await db.LogicalDevices.SingleAsync(device => device.Sources.Any(source => source.ExternalId == "plug-b"));
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, At);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, plugA.Id, "light.isOn", """{"kind":0,"boolValue":true}""", At));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, plugB.Id, "light.isOn", """{"kind":0,"boolValue":false}""", At));
        db.Scenes.Add(scene);
        await db.SaveAllAsync();

        var report = Strip("strip", new SourceChannelReplacement("plug-a", null, "strip", 0), new SourceChannelReplacement("plug-b", null, "strip", 1));
        await sink.DeviceDiscoveredAsync(report, CancellationToken.None);
        await sink.DeviceDiscoveredAsync(report, CancellationToken.None);

        db.ChangeTracker.Clear();
        var strip = await db.LogicalDevices.SingleAsync(device => device.Sources.Any(source => source.ExternalId == "strip"));
        var actions = await db.SceneDeviceActions.AsNoTracking().Where(action => action.SceneId == scene.Id).ToListAsync();
        actions.Should().NotBeEmpty().And.OnlyContain(action => action.LogicalDeviceId == strip.Id);
        actions.Select(action => action.CapabilityKey).Should().BeEquivalentTo("outlet.channels[0].isOn", "outlet.channels[1].isOn");
        foreach (var oldId in new[] { plugA.Id, plugB.Id })
        {
            var old = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == oldId);
            old.IsRetired.Should().BeTrue();
            old.ReplacedByDeviceId.Should().Be(strip.Id);
        }
        (await db.DeviceSources.AsNoTracking().Select(source => source.ExternalId).ToListAsync()).Should().Equal("strip");
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == strip.Id && item.Origin == "collapse")).Should().Be(1,
            "the repeated report finds nothing left to replace");
    }

    [Fact]
    public async Task A_collapse_that_moves_an_exposure_is_announced_to_the_bridge()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var changes = Substitute.For<IConfigChanges>();
        var provider = CreateProvider(db, clock, changes);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        db.SaveAll();
        await using var sink = CreateSink(provider, instanceId, clock);
        await sink.DeviceDiscoveredAsync(Plug("plug-a"), CancellationToken.None);
        db.ChangeTracker.Clear();
        var plugA = await db.LogicalDevices.SingleAsync(device => device.Sources.Any(source => source.ExternalId == "plug-a"));
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(plugA.Id, instanceId, JsonDocument.Parse("""{"isExposed":true}"""), At));
        await db.SaveAllAsync();
        changes.ClearReceivedCalls();

        await sink.DeviceDiscoveredAsync(Strip("strip", new SourceChannelReplacement("plug-a", null, "strip", 0)), CancellationToken.None);

        db.ChangeTracker.Clear();
        var strip = await db.LogicalDevices.SingleAsync(device => device.Sources.Any(source => source.ExternalId == "strip"));
        (await db.DeviceCloudExposures.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal(strip.Id);
        await changes.Received().PublishAsync(ConfigGroup.Matter, Arg.Any<CancellationToken>());
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId, TestClock clock) =>
        new(instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

    private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock, IConfigChanges? changes = null)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices()
                .AddInterceptors(WatchedDbContext.InterceptorFor(changes ?? Substitute.For<IConfigChanges>())).Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}
