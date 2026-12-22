using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Devices.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginDeviceEventSinkOwnershipMaintenanceTests
{
    public PluginDeviceEventSinkOwnershipMaintenanceTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Fact]
    public async Task A_discovered_source_is_known_when_the_discovery_returns_and_gone_when_its_removal_returns()
    {
        await using var provider = await CreateProviderAsync();
        var instanceId = await SeedInstanceAsync(provider);
        var externalId = $"0xown-{Guid.NewGuid():N}";
        var index = provider.GetRequiredService<PluginDeviceOwnershipIndex>();
        await using var sink = CreateSink(provider, instanceId);

        await sink.DeviceDiscoveredAsync(DiscoveredLock(externalId, "Front door"), CancellationToken.None);

        index.TryGet(instanceId, externalId, out var owned).Should().BeTrue();
        owned.PluginInstanceId.Should().Be(instanceId);
        owned.DeviceType.Should().Be("Lock");
        PluginFeedAdmission.Admits(index, instanceId, PluginDeviceTypeScope.NoTypes, owned.LogicalDeviceId, externalId)
            .Should().BeTrue("the first report of the device reaches the plugin that registered it");

        await sink.DeviceRemovedAsync(externalId, CancellationToken.None);
        index.TryGet(instanceId, externalId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task Two_instances_sharing_one_index_resolve_each_source_to_its_own_owner()
    {
        await using var provider = await CreateProviderAsync();
        var a = await SeedInstanceAsync(provider);
        var b = await SeedInstanceAsync(provider);
        var extA = $"0xa-{Guid.NewGuid():N}";
        var extB = $"0xb-{Guid.NewGuid():N}";
        var index = provider.GetRequiredService<PluginDeviceOwnershipIndex>();
        await using var sinkA = CreateSink(provider, a);
        await using var sinkB = CreateSink(provider, b);

        await sinkA.DeviceDiscoveredAsync(DiscoveredLock(extA, "A lock"), CancellationToken.None);
        index.TryGet(a, extA, out var ownedA).Should().BeTrue();
        ownedA.PluginInstanceId.Should().Be(a);

        await sinkB.DeviceDiscoveredAsync(DiscoveredClimate(extB, "B thermostat"), CancellationToken.None);
        index.TryGet(b, extB, out var ownedB).Should().BeTrue();
        ownedB.PluginInstanceId.Should().Be(b);
        ownedB.DeviceType.Should().Be("Climate");
    }

    [Fact]
    public async Task A_discovery_with_another_type_points_the_index_at_the_new_device()
    {
        await using var provider = await CreateProviderAsync();
        var instanceId = await SeedInstanceAsync(provider);
        var index = provider.GetRequiredService<PluginDeviceOwnershipIndex>();
        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(Lamp(), CancellationToken.None);
        index.TryGet(instanceId, "lamp", out var before).Should().BeTrue();

        await sink.DeviceDiscoveredAsync(new DiscoveredSwitchDevice("lamp", "Lamp", null,
            [new DiscoveredSwitchChannel(0, "Switch", "state", true)]), CancellationToken.None);

        index.TryGet(instanceId, "lamp", out var after).Should().BeTrue();
        after.LogicalDeviceId.Should().Be(await OwnerOfAsync(provider, "lamp")).And.NotBe(before.LogicalDeviceId);
        after.DeviceType.Should().Be("Switch");
    }

    [Fact]
    public async Task A_discovery_that_does_not_know_the_type_keeps_the_stored_type_in_the_index()
    {
        await using var provider = await CreateProviderAsync();
        var instanceId = await SeedInstanceAsync(provider);
        var index = provider.GetRequiredService<PluginDeviceOwnershipIndex>();
        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(Lamp(), CancellationToken.None);

        await sink.DeviceDiscoveredAsync(new DiscoveredUnknownDevice("lamp", "Lamp", null), CancellationToken.None);

        index.TryGet(instanceId, "lamp", out var owned).Should().BeTrue();
        owned.DeviceType.Should().Be("Light");
    }

    [Fact]
    public async Task A_type_change_reported_under_the_topic_points_the_stored_id_at_the_new_device()
    {
        await using var provider = await CreateProviderAsync();
        var instanceId = await SeedInstanceAsync(provider);
        var index = provider.GetRequiredService<PluginDeviceOwnershipIndex>();
        await using var sink = CreateSink(provider, instanceId);
        await sink.DeviceDiscoveredAsync(Lamp(topic: "hall_lamp"), CancellationToken.None);
        index.TryGet(instanceId, "lamp", out var before).Should().BeTrue();

        await sink.DeviceCapabilitiesChangedAsync("hall_lamp", new CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Switch,
            [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, true, "State")]), CancellationToken.None);

        index.TryGet(instanceId, "lamp", out var after).Should().BeTrue();
        after.LogicalDeviceId.Should().Be(await OwnerOfAsync(provider, "lamp")).And.NotBe(before.LogicalDeviceId);
        index.TryGet(instanceId, "hall_lamp", out _).Should().BeFalse();
    }

    private static async Task<Guid> SeedInstanceAsync(ServiceProvider provider)
    {
        var instanceId = Guid.NewGuid();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);
        return instanceId;
    }

    private static async Task<Guid> OwnerOfAsync(ServiceProvider provider, string externalId)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices
            .Where(device => device.Sources.Any(source => source.ExternalId == externalId))
            .Select(device => device.Id)
            .SingleAsync();
    }

    private static DiscoveredLightDevice Lamp(string? topic = null) =>
        new("lamp", "Lamp", topic, new DiscoveredToggleFeature("state", "State", true));

    private static DiscoveredLockDevice DiscoveredLock(string externalId, string friendlyName) =>
        new(externalId, friendlyName, null,
            new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true,
                new[] { LockStateTokens.Locked, LockStateTokens.Unlocked, LockStateTokens.Jammed }));

    private static DiscoveredClimateDevice DiscoveredClimate(string externalId, string friendlyName) =>
        new(externalId, friendlyName, null,
            new DiscoveredNumericFeature("current_temperature", "Current Temperature", IsControllable: false, -50, 100),
            new DiscoveredNumericFeature("setpoint", "Target Temperature", IsControllable: true, 5, 35));

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId) =>
        new(instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(),
            Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureDeviceEventSink>>());

    private static async Task<ServiceProvider> CreateProviderAsync()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 19, 9, 0, 0, TimeSpan.Zero));
        var databaseName = Guid.NewGuid().ToString("N");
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
        services.AddDeviceSnapshot(connectionString);
        services.AddIngestViewCaching();
        services.AddDbContext<ReeveDbContext>((sp, options) =>
        {
            options.UseNpgsql(connectionString).UseTimescaleDb().WithIngestViewCaching(sp).AddInterceptors(sp.GetRequiredService<ConfigChangeInterceptor>());
        });
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton<Reeve.Infrastructure.Devices.IDeviceHistorySweepSignal>(new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()));
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());

        TelemetryRedisTestSupport.RegisterStore(services, clock);
        var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        TestDbContextFactory.MigrateEveryChain(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        await provider.GetRequiredService<IConfigSnapshot>().ReloadAsync(CancellationToken.None);
        return provider;
    }
}
