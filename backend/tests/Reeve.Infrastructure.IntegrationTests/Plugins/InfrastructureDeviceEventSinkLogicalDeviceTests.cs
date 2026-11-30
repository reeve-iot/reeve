using System.Reflection;
using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkLogicalDeviceTests
{
    public InfrastructureDeviceEventSinkLogicalDeviceTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Fact]
    public async Task DeviceDiscoveredAsync_creates_logical_device_and_source()
    {
        var now = new DateTimeOffset(2026, 4, 27, 9, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);

        var instanceId = Guid.NewGuid();
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice(
                "0x00124b0022aa55bb",
                "Kitchen Light",
                "kitchen_light",
                new DiscoveredToggleFeature("state", "State", true),
                new DiscoveredNumericFeature("brightness", "Brightness", true, 0, 255)),
            CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync();

        logicalDevice.DeviceType.Should().Be("Light");
        logicalDevice.FriendlyName.Should().Be("Kitchen Light");
        logicalDevice.Sources.Should().ContainSingle();
        logicalDevice.Sources.Single().ExternalId.Should().Be("0x00124b0022aa55bb");
        logicalDevice.Sources.Single().Capabilities.Select(c => c.CapabilityKey)
            .Should().BeEquivalentTo(["light.isOn", "light.brightness"]);

        await notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e =>
                e.LogicalDeviceId == logicalDevice.Id &&
                e.Snapshot.Sources.Count == 1),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeviceDiscoveredAsync_persists_canonical_capability_descriptor_on_the_per_source_row()
    {
        var now = new DateTimeOffset(2026, 6, 4, 9, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);

        var instanceId = Guid.NewGuid();
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice(
                "0xdescriptor01",
                "Descriptor Light",
                "descriptor_light",
                new DiscoveredToggleFeature("state", "State", true),
                new DiscoveredNumericFeature("brightness", "Brightness", true, 0, 100),
                ColorTemperature: null,
                Color: new DiscoveredColorFeature("r", "g", "b", "Color", true)),
            CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync();

        var currentState = logicalDevice.Sources.Single().CurrentState;
        currentState.Should().NotBeNull("discovery must upsert the per-source row carrying the descriptor");
        currentState!.CapabilityDescriptorJson.Should().NotBeNull("the canonical descriptor is persisted at discovery");

        var descriptor = currentState.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);
        descriptor!.DeviceType.Should().Be(CanonicalDeviceType.Light);
        descriptor.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            new[] { "light.isOn", "light.brightness", "light.color" },
            "presence — colorTemperature was null so it is absent");

        var brightness = descriptor.Capabilities.Single(c => c.Key == "light.brightness");
        brightness.Unit.Should().Be("percent", "the canonical unit comes from the catalog, not the vendor unit");
        brightness.Min.Should().Be(0d, "the producer's canonical-unit range is forwarded into the descriptor");
        brightness.Max.Should().Be(100d);
    }

    [Fact]
    public async Task DeviceDiscoveredAsync_rediscovery_updates_capabilities_on_existing_source()
    {
        var now = new DateTimeOffset(2026, 4, 27, 9, 20, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);

        var instanceId = Guid.NewGuid();
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice(
                "0xrediscovery",
                "Rediscovery Light",
                "rediscovery_light",
                new DiscoveredToggleFeature("state", "State", true)),
            CancellationToken.None);

        clock.UtcNow = now.AddMinutes(1);
        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice(
                "0xrediscovery",
                "Rediscovery Light",
                "rediscovery_light",
                new DiscoveredToggleFeature("state", "State", true),
                new DiscoveredNumericFeature("brightness", "Brightness", true, 0, 255),
                new DiscoveredNumericFeature("color_temp", "Color Temp", true, 153, 500)),
            CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync();

        logicalDevice.Sources.Should().ContainSingle();
        logicalDevice.Sources.Single().Capabilities.Select(c => c.CapabilityKey)
            .Should().BeEquivalentTo(["light.isOn", "light.brightness", "light.colorTemperature"]);
    }

    [Fact]
    public async Task Type_change_rehomes_capability_rows_and_routes_the_next_state_to_the_target()
    {
        var now = new DateTimeOffset(2026, 4, 27, 9, 25, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);
        var instanceId = Guid.NewGuid();
        const string sourceId = "rehome-source";
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);

        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(new DiscoveredLightDevice(sourceId, "Lamp", null,
            new DiscoveredToggleFeature("state", "State", true)), CancellationToken.None);
        Guid oldId;
        Guid sourceRowId;
        await using (var initial = provider.CreateAsyncScope())
        {
            var db = initial.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.DeviceSources.SingleAsync(source => source.ExternalId == sourceId);
            sourceRowId = row.Id;
            oldId = await db.LogicalDevices.Where(device => device.Sources.Any(source => source.Id == row.Id))
                .Select(device => device.Id).SingleAsync();
        }

        clock.UtcNow = now.AddMinutes(1);
        await sink.DeviceDiscoveredAsync(new DiscoveredSwitchDevice(sourceId, "Lamp", null,
            [new DiscoveredSwitchChannel(0, "Switch", "state", true)]), CancellationToken.None);
        Guid targetId;
        await using (var current = provider.CreateAsyncScope())
        {
            var db = current.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var source = await db.DeviceSources.SingleAsync(row => row.Id == sourceRowId);
            targetId = await db.LogicalDevices.Where(device => device.Sources.Any(item => item.Id == source.Id))
                .Select(device => device.Id).SingleAsync();
            targetId.Should().NotBe(oldId);
            (await db.DeviceCapabilities.AnyAsync(capability => capability.LogicalDeviceId == targetId
                && capability.CapabilityKey.StartsWith("switch."))).Should().BeTrue();
        }

        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.ProcessedStateUpdateObserver = (_, _, _) => processed.TrySetResult();
        await sink.DeviceStateChangedAsync(sourceId, "{}", CancellationToken.None);
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await sink.WaitForSinkFlushAsync();
        await notifier.Received().NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(item => item.LogicalDeviceId == oldId), Arg.Any<CancellationToken>());
        await notifier.Received().NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(item => item.LogicalDeviceId == targetId), Arg.Any<CancellationToken>());
        await WaitUntilAsync(provider, async db =>
            await db.DeviceSources.Where(source => source.Id == sourceRowId)
                .AnyAsync(source => EF.Property<Guid>(source, "LogicalDeviceId") == targetId));
    }

    [Fact]
    public async Task Discovery_type_change_points_the_ownership_index_at_the_target()
    {
        var now = new DateTimeOffset(2026, 4, 27, 9, 25, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, Substitute.For<ILogicalDeviceRealtimeNotifier>());
        var instanceId = Guid.NewGuid();
        const string sourceId = "ownership-source";
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        var ownership = Substitute.For<IPluginDeviceOwnershipIndex>();

        await using var sink = CreateSink(provider, instanceId, ownership);
        await sink.DeviceDiscoveredAsync(new DiscoveredLightDevice(sourceId, "Lamp", null,
            new DiscoveredToggleFeature("state", "State", true)), CancellationToken.None);
        clock.UtcNow = now.AddMinutes(1);
        await sink.DeviceDiscoveredAsync(new DiscoveredSwitchDevice(sourceId, "Lamp", null,
            [new DiscoveredSwitchChannel(0, "Switch", "state", true)]), CancellationToken.None);

        await using var verify = provider.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var owner = await db.LogicalDevices.Where(device => device.Sources.Any(source => source.ExternalId == sourceId))
            .Select(device => device.Id).SingleAsync();
        var lastUpsert = ownership.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ownership.Upsert))
            .Select(call => (OwnedDevice)call.GetArguments()[1]!).Last();
        lastUpsert.LogicalDeviceId.Should().Be(owner);
    }

    [Fact]
    public async Task Capabilities_change_type_change_moves_ownership_and_notifies_both_devices()
    {
        var now = new DateTimeOffset(2026, 4, 27, 9, 25, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);
        var instanceId = Guid.NewGuid();
        const string sourceId = "capabilities-source";
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        var ownership = Substitute.For<IPluginDeviceOwnershipIndex>();

        await using var sink = CreateSink(provider, instanceId, ownership);
        await sink.DeviceDiscoveredAsync(new DiscoveredLightDevice(sourceId, "Lamp", null,
            new DiscoveredToggleFeature("state", "State", true)), CancellationToken.None);
        Guid oldId;
        await using (var initial = provider.CreateAsyncScope())
        {
            var db = initial.ServiceProvider.GetRequiredService<ReeveDbContext>();
            oldId = await db.LogicalDevices.Where(device => device.Sources.Any(source => source.ExternalId == sourceId))
                .Select(device => device.Id).SingleAsync();
        }
        notifier.ClearReceivedCalls();
        ownership.ClearReceivedCalls();

        clock.UtcNow = now.AddMinutes(1);
        await sink.DeviceCapabilitiesChangedAsync(sourceId, new CapabilityAvailabilityDescriptor(CanonicalDeviceType.Switch,
            [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, true, "State")]), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        await using var verify = provider.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var targetId = await verifyDb.LogicalDevices.Where(device => device.Sources.Any(source => source.ExternalId == sourceId))
            .Select(device => device.Id).SingleAsync();
        targetId.Should().NotBe(oldId);
        var lastUpsert = ownership.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ownership.Upsert))
            .Select(call => (OwnedDevice)call.GetArguments()[1]!).Last();
        lastUpsert.LogicalDeviceId.Should().Be(targetId);
        await notifier.Received().NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(item => item.LogicalDeviceId == oldId), Arg.Any<CancellationToken>());
        await notifier.Received().NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(item => item.LogicalDeviceId == targetId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Type_change_correlates_onboarding_with_the_device_the_source_now_lives_on()
    {
        var now = new DateTimeOffset(2026, 4, 27, 9, 25, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var onboarding = Substitute.For<Reeve.Application.Onboarding.IOnboardingCorrelationService>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, Substitute.For<ILogicalDeviceRealtimeNotifier>(), onboarding);
        var instanceId = Guid.NewGuid();
        const string sourceId = "onboarding-source";
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);

        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(new DiscoveredLightDevice(sourceId, "Lamp", null,
            new DiscoveredToggleFeature("state", "State", true)), CancellationToken.None);
        clock.UtcNow = now.AddMinutes(1);
        await sink.DeviceDiscoveredAsync(new DiscoveredSwitchDevice(sourceId, "Lamp", null,
            [new DiscoveredSwitchChannel(0, "Switch", "state", true)]), CancellationToken.None);

        await using var verify = provider.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var owner = await db.LogicalDevices.Where(device => device.Sources.Any(source => source.ExternalId == sourceId))
            .Select(device => device.Id).SingleAsync();
        var last = onboarding.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(onboarding.CorrelateDeviceAsync))
            .Last().GetArguments();
        last[2].Should().Be(owner.ToString());
    }

    [Fact]
    public async Task DeviceAvailabilityChangedAsync_updates_source_health_for_existing_logical_device()
    {
        var initialTime = new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero);
        var updatedTime = initialTime.AddMinutes(2);
        var clock = new TestClock(initialTime);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);
        var instanceId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice(
                "0xhealth",
                "Health Light",
                "health_light",
                new DiscoveredToggleFeature("state", "State", true)),
            CancellationToken.None);

        notifier.ClearReceivedCalls();
        clock.UtcNow = updatedTime;
        await sink.DeviceAvailabilityChangedAsync("health_light", false, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logicalDevice = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync();
        var source = logicalDevice.Sources.Single();

        source.Health.Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);
        source.LastSeenAtUtc.Should().Be(updatedTime);

        await notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(e =>
                e.LogicalDeviceId == logicalDevice.Id &&
                e.Snapshot.Sources.Single().Health == SourceHealth.Offline),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeviceAvailabilityChangedAsync_offline_leaves_the_state_rows_last_report_alone()
    {
        var reportedAt = new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(reportedAt);
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, Substitute.For<ILogicalDeviceRealtimeNotifier>());
        var instanceId = Guid.NewGuid();
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);

        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice("0xquiet", "Quiet Light", "quiet_light", new DiscoveredToggleFeature("state", "State", true)),
            CancellationToken.None);
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.ProcessedStateUpdateObserver = (_, _, _) => processed.TrySetResult();
        await sink.DeviceStateChangedAsync("quiet_light", "{}", CancellationToken.None);
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        clock.UtcNow = reportedAt.AddHours(5);
        await sink.DeviceAvailabilityChangedAsync("quiet_light", false, CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var source = await db.DeviceSources.SingleAsync();
        source.Health.Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);
        await WaitUntilAsync(provider, scoped =>
            scoped.DeviceCurrentStates.AnyAsync(state => state.DeviceSourceId == source.Id));
        (await db.DeviceCurrentStates.AsNoTracking().SingleAsync(state => state.DeviceSourceId == source.Id)).LastSeenAtUtc
            .Should().Be(reportedAt, "going offline is not a report, so the last report keeps its time");
    }

    [Fact]
    public async Task A_state_report_after_the_host_recorded_the_session_absent_lifts_the_mark()
    {
        var reportedAt = new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(reportedAt);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);
        var instanceId = Guid.NewGuid();
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(
            new DiscoveredLightDevice("0xsession", "Session Light", "session_light", new DiscoveredToggleFeature("state", "State", true)),
            CancellationToken.None);
        await ReportStateAsync(sink, "session_light");

        clock.UtcNow = reportedAt.AddMinutes(5);
        await using (var scope = provider.CreateAsyncScope())
        {
            var outage = new PluginInstanceOutage(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), clock, notifier,
                scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>(),
                scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>(),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.AutomationFreshnessOptions()),
                Substitute.For<ILogger<PluginInstanceOutage>>());
            (await outage.RecordSessionAbsentAsync(instanceId, clock.UtcNow, CancellationToken.None)).Should().HaveCount(1);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var held = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceSources.AsNoTracking().SingleAsync();
            held.Health.Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);
            held.OfflineByHost.Should().BeTrue();
        }

        clock.UtcNow = reportedAt.AddMinutes(6);
        await ReportStateAsync(sink, "session_light");

        await WaitUntilAsync(provider, async db =>
        {
            var source = await db.DeviceSources.AsNoTracking().SingleAsync();
            return source.Health == Reeve.Domain.Entities.SourceHealth.Online && !source.OfflineByHost;
        });
    }

    private static async Task ReportStateAsync(InfrastructureDeviceEventSink sink, string sourceId)
    {
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.AfterCommitBatchAsync = _ =>
        {
            committed.TrySetResult();
            return Task.CompletedTask;
        };
        await sink.DeviceStateChangedAsync(sourceId, "{}", CancellationToken.None);
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task DeviceAvailabilityChangedAsync_without_prior_discovery_is_noop()
    {
        var now = new DateTimeOffset(2026, 4, 27, 10, 45, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);

        var instanceId = Guid.NewGuid();
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(instanceId);
        }

        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceAvailabilityChangedAsync("missing-source", false, CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await dbContext.LogicalDevices.CountAsync()).Should().Be(0);
        await notifier.DidNotReceiveWithAnyArgs().NotifyLogicalDeviceChangedAsync(default!, default);
    }

    private static ServiceProvider CreateProvider(string databaseName, TestClock clock, ILogicalDeviceRealtimeNotifier notifier,
        Reeve.Application.Onboarding.IOnboardingCorrelationService? onboarding = null)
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
        services.AddDbContext<ReeveDbContext>((sp, options) =>
        {
            options.UseNpgsql(connectionString).UseTimescaleDb().WithIngestViewCaching(sp);
        });
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(notifier);
        if (onboarding is not null) services.AddSingleton(onboarding);
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());

        TelemetryRedisTestSupport.RegisterStore(services, clock);
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        TestDbContextFactory.MigrateEveryChain(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        return provider;
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId,
        IPluginDeviceOwnershipIndex? ownership = null)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(),
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
            ownershipIndex: ownership);
    }

    private static async Task WaitUntilAsync(ServiceProvider provider, Func<ReeveDbContext, Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            await using var scope = provider.CreateAsyncScope();
            if (await condition(scope.ServiceProvider.GetRequiredService<ReeveDbContext>())) return;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The row was not committed in time.");
            await Task.Delay(20);
        }
    }

    private static async Task InvokePrivateAsync(object instance, string methodName, params object[] args)
    {
        var method = instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull("integration-style tests call plugin internals to drive event paths");

        var task = method!.Invoke(instance, args) as Task;
        task.Should().NotBeNull();
        await task!;
    }
}
