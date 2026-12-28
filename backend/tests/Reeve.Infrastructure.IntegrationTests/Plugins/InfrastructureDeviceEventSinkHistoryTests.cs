using System.Linq.Expressions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkHistoryTests
{
    [Fact]
    public async Task DeviceEventOccurredAsync_persists_a_history_row_that_the_query_service_returns()
    {
        var now = new DateTimeOffset(2026, 6, 9, 9, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredSceneControllerDevice(
                "0xremote01", "Hallway Remote", "hallway_remote",
                new[] { DeviceEventTypeTokens.ButtonDoubleClick, DeviceEventTypeTokens.SceneControllerScene }),
            CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xremote01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.SceneControllerScene,
                new DeviceEventPayload(SceneId: "movie"), now),
            cancellationToken: CancellationToken.None);
        await sink.DeviceEventOccurredAsync(
            "0xremote01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.ButtonDoubleClick,
                new DeviceEventPayload(ButtonIndex: 1), now.AddMinutes(1)),
            cancellationToken: CancellationToken.None);
        await sink.DeviceEventOccurredAsync(
            "0xremote01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.DialRotated,
                new DeviceEventPayload(ButtonIndex: 2) { Steps = -3 }, now.AddMinutes(2)),
            cancellationToken: CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.SingleAsync();

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));
        var queryService = new DeviceEventLogQueryService(dbContext, authorization, TestDeviceAccess.SessionCaller());

        var events = await queryService.GetRecentEventsAsync(Guid.NewGuid(), deviceId: logicalDevice.Id);

        events.Should().HaveCount(3);
        events.Should().Contain(e => e.EventType == DeviceEventTypeTokens.DialRotated && e.ButtonIndex == 2 && e.Steps == -3);
        events.Select(e => e.EventType).Should().ContainInOrder(
            DeviceEventTypeTokens.DialRotated,
            DeviceEventTypeTokens.ButtonDoubleClick, DeviceEventTypeTokens.SceneControllerScene);
        events.Should().Contain(e => e.EventType == DeviceEventTypeTokens.ButtonDoubleClick && e.ButtonIndex == 1);
        events.Should().Contain(e => e.EventType == DeviceEventTypeTokens.SceneControllerScene && e.SceneId == "movie");
        events.Should().NotBeEmpty().And.OnlyContain(e => e.DeviceId == logicalDevice.Id);
    }

    [Fact]
    public async Task DeviceEventOccurredAsync_round_trips_the_camera_detection_payload_into_history()
    {
        var now = new DateTimeOffset(2026, 8, 12, 9, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice(
                "0xcam01", "Front Door", "front_door",
                MotionDetection: new DiscoveredToggleFeature("motion_detection", "Motion Detection", true),
                ChimeEnabled: new DiscoveredToggleFeature("chime_enabled", "Chime", true)),
            CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraObjectDetected,
                new DeviceEventPayload(ObjectClass: "person", Zone: "driveway", Confidence: 0.92), now),
            cancellationToken: CancellationToken.None);
        await sink.DeviceEventOccurredAsync(
            "0xcam01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraChimePlayed,
                new DeviceEventPayload(ChimeSound: "westminster"), now.AddMinutes(1)),
            cancellationToken: CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.SingleAsync();

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));
        var queryService = new DeviceEventLogQueryService(dbContext, authorization, TestDeviceAccess.SessionCaller());

        var events = await queryService.GetRecentEventsAsync(Guid.NewGuid(), deviceId: logicalDevice.Id);

        events.Should().HaveCount(2);

        var detection = events.Single(e => e.EventType == DeviceEventTypeTokens.CameraObjectDetected);
        detection.ObjectClass.Should().Be("person");
        detection.Zone.Should().Be("driveway");
        detection.Confidence.Should().Be(0.92);
        detection.ChimeSound.Should().BeNull();

        var chime = events.Single(e => e.EventType == DeviceEventTypeTokens.CameraChimePlayed);
        chime.ChimeSound.Should().Be("westminster");
        chime.ObjectClass.Should().BeNull();
        chime.Zone.Should().BeNull();
        chime.Confidence.Should().BeNull();
    }

    [Fact]
    public async Task DeviceEventOccurredAsync_round_trips_the_event_id_into_history()
    {
        var now = new DateTimeOffset(2026, 8, 24, 23, 14, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice(
                "0xcam01", "Driveway", "driveway",
                MotionDetection: new DiscoveredToggleFeature("motion_detection", "Motion Detection", true)),
            CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraObjectDetected,
                new DeviceEventPayload(ObjectClass: "car", Zone: "driveway", Confidence: 0.88)
                { EventId = "1755031234.567-abcd" },
                now),
            cancellationToken: CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraObjectDetected,
                new DeviceEventPayload(ObjectClass: "car", Zone: "driveway", Confidence: 0.91)
                { EventId = "1755031240.111-efgh" },
                now.AddSeconds(6)),
            cancellationToken: CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam01",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraDoorbellPressed,
                new DeviceEventPayload(), now.AddMinutes(1)),
            cancellationToken: CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.SingleAsync();

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));
        var queryService = new DeviceEventLogQueryService(dbContext, authorization, TestDeviceAccess.SessionCaller());

        var events = await queryService.GetRecentEventsAsync(Guid.NewGuid(), deviceId: logicalDevice.Id);

        events.Should().HaveCount(3);
        events.Where(e => e.EventType == DeviceEventTypeTokens.CameraObjectDetected)
            .Select(e => e.EventId)
            .Should().BeEquivalentTo(new[] { "1755031234.567-abcd", "1755031240.111-efgh" });
        events.Single(e => e.EventType == DeviceEventTypeTokens.CameraDoorbellPressed)
            .EventId.Should().BeNull();
    }

    [Fact]
    public async Task DeviceEventOccurredAsync_round_trips_a_heard_sound_into_history()
    {
        var now = new DateTimeOffset(2026, 9, 2, 8, 14, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice("0xcam03", "Nursery", "nursery"),
            CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam03",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraSoundDetected,
                new DeviceEventPayload() { SoundClass = "crying" },
                now),
            cancellationToken: CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.SingleAsync();

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));
        var queryService = new DeviceEventLogQueryService(dbContext, authorization, TestDeviceAccess.SessionCaller());

        var events = await queryService.GetRecentEventsAsync(Guid.NewGuid(), deviceId: logicalDevice.Id);

        events.Should().HaveCount(1);

        var sound = events.Single(e => e.EventType == DeviceEventTypeTokens.CameraSoundDetected);
        sound.SoundClass.Should().Be("crying");
        sound.ObjectClass.Should().BeNull("a sound the camera heard is not a class it saw");
    }

    [Fact]
    public async Task DeviceEventOccurredAsync_round_trips_a_recognised_plate_into_history()
    {
        var now = new DateTimeOffset(2026, 8, 24, 23, 14, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice(
                "0xcam02", "Gate", "gate",
                MotionDetection: new DiscoveredToggleFeature("motion_detection", "Motion Detection", true)),
            CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam02",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraObjectDetected,
                new DeviceEventPayload(ObjectClass: "car", Zone: "gate", Confidence: 0.88)
                {
                    EventId = "1755012345.123456-abcdef",
                },
                now),
            cancellationToken: CancellationToken.None);

        await sink.DeviceEventOccurredAsync(
            "0xcam02",
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.CameraPlateRecognized,
                new DeviceEventPayload(Zone: "gate")
                {
                    EventId = "1755012345.123456-abcdef",
                    Plate = "WX12345",
                    PlateScore = 0.79,
                },
                now.AddSeconds(3)),
            cancellationToken: CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.SingleAsync();

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));
        var queryService = new DeviceEventLogQueryService(dbContext, authorization, TestDeviceAccess.SessionCaller());

        var events = await queryService.GetRecentEventsAsync(Guid.NewGuid(), deviceId: logicalDevice.Id);

        events.Should().HaveCount(2);

        var detection = events.Single(e => e.EventType == DeviceEventTypeTokens.CameraObjectDetected);
        detection.EventId.Should().Be("1755012345.123456-abcdef",
            "without the event id the link block has nothing to bind to");
        detection.Plate.Should().BeNull("an object detection carries no plate");
        detection.PlateScore.Should().BeNull();

        var plate = events.Single(e => e.EventType == DeviceEventTypeTokens.CameraPlateRecognized);
        plate.Plate.Should().Be("WX12345");
        plate.PlateScore.Should().Be(0.79);
        plate.EventId.Should().Be("1755012345.123456-abcdef",
            "the recognition belongs to the SAME tracked object as the detection");
        plate.ObjectClass.Should().BeNull();
        plate.Confidence.Should().BeNull("the detector's confidence and the reader's score are different numbers");
    }

    [Fact]
    public async Task The_newest_rotation_of_every_button_index_is_read_however_often_another_dial_turned()
    {
        var now = new DateTimeOffset(2026, 9, 2, 8, 14, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredSceneControllerDevice(
                "0xremote02", "Desk Remote", "desk_remote", new[] { DeviceEventTypeTokens.DialRotated }),
            CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var deviceId = (await dbContext.LogicalDevices.SingleAsync()).Id;

        DeviceEventLog Row(string type, int buttonIndex, DateTimeOffset at) => new(
            Guid.NewGuid(), deviceId, at, type, buttonIndex, clickCount: null, sceneId: null, rawJson: null);

        var busy = Enumerable.Range(0, 120)
            .Select(i => Row(DeviceEventTypeTokens.DialRotated, 2, now.AddSeconds(i)))
            .ToArray();
        var older = Row(DeviceEventTypeTokens.DialRotated, 5, now.AddHours(-2));
        var third = Row(DeviceEventTypeTokens.DialRotated, 8, now.AddHours(-1));
        dbContext.DeviceEventLogs.AddRange(busy);
        dbContext.DeviceEventLogs.AddRange(
            older,
            third,
            Row(DeviceEventTypeTokens.DialRotated, 5, now.AddHours(-3)),
            Row(DeviceEventTypeTokens.ButtonDoubleClick, 5, now.AddHours(1)),
            Row(DeviceEventTypeTokens.ButtonDoubleClick, 0, now.AddHours(1)));
        await dbContext.SaveChangesAsync();

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));
        var queryService = new DeviceEventLogQueryService(dbContext, authorization, TestDeviceAccess.SessionCaller());

        var events = await queryService.GetRecentEventsAsync(
            Guid.NewGuid(), deviceId, limit: 100, rotations: RotationFilter.LatestPerButton);

        events.Select(e => e.Id).Should().Equal(busy[^1].Id, third.Id, older.Id);
    }

    private static ServiceProvider CreateProvider(string databaseName, TestClock clock)
    {
        var dbName = $"infra_test_{databaseName.ToLowerInvariant()}";
        if (dbName.Length > 63) dbName = "db_" + Guid.NewGuid().ToString("n")[..8] + "_" + dbName[^40..];
        var connectionString = $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={dbName};Username=reeve;Password=reeve;Include Error Detail=true;Pooling=false;Command Timeout=120";

        using (var connection = new Npgsql.NpgsqlConnection($"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database=reeve;Username=reeve;Password=reeve;Include Error Detail=true;Pooling=false;Command Timeout=120"))
        {
            connection.Open();
            using (var terminate = new Npgsql.NpgsqlCommand(
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}' AND pid <> pg_backend_pid();",
                connection))
            {
                terminate.ExecuteNonQuery();
            }
            using (var drop = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);", connection))
            {
                drop.ExecuteNonQuery();
            }
            using (var create = new Npgsql.NpgsqlCommand($"CREATE DATABASE \"{dbName}\";", connection))
            {
                create.ExecuteNonQuery();
            }
        }

        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddDbContext<ReeveDbContext>((sp, options) => options.UseNpgsql(connectionString).UseTimescaleDb().WithIngestViewCaching(sp));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());

        services.AddSingleton<TelemetryLastValues>();
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        TestDbContextFactory.MigrateEveryChain(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        return provider;
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(),
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }
}
