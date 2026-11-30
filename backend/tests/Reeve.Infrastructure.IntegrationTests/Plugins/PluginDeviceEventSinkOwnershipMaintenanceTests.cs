using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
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
    public async Task Discover_upserts_into_the_ownership_index_then_remove_drops_it()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 19, 9, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);

        var instanceId = Guid.NewGuid();
        var externalId = $"0xown-{Guid.NewGuid():N}";
        using (var seedScope = provider.CreateScope())
            seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>().SeedPluginInstance(instanceId);

        var index = new PluginDeviceOwnershipIndex();
        await using var sink = CreateSinkWithIndex(provider, instanceId, index);

        await sink.DeviceDiscoveredAsync(DiscoveredLock(externalId, "Front door"), CancellationToken.None);

        index.TryGet(instanceId, externalId, out var owned).Should().BeTrue();
        owned.PluginInstanceId.Should().Be(instanceId);
        owned.DeviceType.Should().Be("Lock");

        await sink.DeviceRemovedAsync(externalId, CancellationToken.None);
        index.TryGet(instanceId, externalId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task Two_instances_sharing_one_index_resolve_each_source_to_its_own_owner()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 19, 9, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var provider = CreateProvider(Guid.NewGuid().ToString("N"), clock, notifier);

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var extA = $"0xa-{Guid.NewGuid():N}";
        var extB = $"0xb-{Guid.NewGuid():N}";
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(a);
            db.SeedPluginInstance(b);
        }

        var index = new PluginDeviceOwnershipIndex();
        await using var sinkA = CreateSinkWithIndex(provider, a, index);
        await using var sinkB = CreateSinkWithIndex(provider, b, index);

        await sinkA.DeviceDiscoveredAsync(DiscoveredLock(extA, "A lock"), CancellationToken.None);
        index.TryGet(a, extA, out var ownedA).Should().BeTrue();
        ownedA.PluginInstanceId.Should().Be(a);

        await sinkB.DeviceDiscoveredAsync(DiscoveredClimate(extB, "B thermostat"), CancellationToken.None);
        index.TryGet(b, extB, out var ownedB).Should().BeTrue();
        ownedB.PluginInstanceId.Should().Be(b);
        ownedB.DeviceType.Should().Be("Climate");
    }

    private static DiscoveredLockDevice DiscoveredLock(string externalId, string friendlyName) =>
        new(externalId, friendlyName, null,
            new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true,
                new[] { LockStateTokens.Locked, LockStateTokens.Unlocked, LockStateTokens.Jammed }));

    private static DiscoveredClimateDevice DiscoveredClimate(string externalId, string friendlyName) =>
        new(externalId, friendlyName, null,
            new DiscoveredNumericFeature("current_temperature", "Current Temperature", IsControllable: false, -50, 100),
            new DiscoveredNumericFeature("setpoint", "Target Temperature", IsControllable: true, 5, 35));

    private static InfrastructureDeviceEventSink CreateSinkWithIndex(ServiceProvider provider, Guid instanceId, IPluginDeviceOwnershipIndex index) =>
        new(instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(),
            Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureDeviceEventSink>>(),
            pluginTypeId: null,
            ownershipIndex: index);

    private static ServiceProvider CreateProvider(string databaseName, TestClock clock, ILogicalDeviceRealtimeNotifier notifier)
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
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton<Reeve.Infrastructure.Devices.IDeviceHistorySweepSignal>(new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()));
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());

        TelemetryRedisTestSupport.RegisterStore(services, clock);
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        TestDbContextFactory.MigrateEveryChain(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        return provider;
    }
}
