using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal static class TelemetryIngestHarness
{
    public static (Guid InstanceId, Guid DeviceId) SeedSensor(ReeveDbContext db, string externalId, DateTimeOffset at)
    {
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, externalId, "Probe", "Sensor", null, DeviceAvailability.Online, at, instanceId);
        db.SaveChanges();
        return (instanceId, deviceId);
    }

    public static ServiceProvider CreateProvider(ReeveDbContext db, TestClock clock, IConnectionMultiplexer redis, Action<IServiceCollection>? configure = null)
    {
        var connectionString = db.Database.GetConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        services.AddSingleton(redis);
        services.AddSingleton<RedisTelemetryLastValueStore>(sp => new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => redis), clock,
            sp.GetRequiredService<ILogger<RedisTelemetryLastValueStore>>())
        {
            OperationTimeout = TelemetryRedisTestSupport.OperationTimeout,
        });
        services.AddSingleton<ITelemetryLastValueStore>(sp => sp.GetRequiredService<RedisTelemetryLastValueStore>());
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static async Task InstallDeltaUsageMetersAsync(ServiceProvider services, ReeveDbContext db)
    {
        var rows = await UtilityMeterStateLoader.LoadAsync(db, CancellationToken.None);
        services.GetRequiredService<SettableConfigView<UtilityMeterState>>()
            .Set(new UtilityMeterState(rows.ToFrozenSet()));
    }

    public static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId, TestClock clock) =>
        new(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

    public static async Task IngestAsync(InfrastructureDeviceEventSink sink, string externalId, string json, DateTimeOffset? observedAtUtc = null)
    {
        await ((ISourceTimedDeviceStateSink)sink).DeviceStateChangedAsync(externalId, json, observedAtUtc, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
    }
}

internal static class TelemetryRedisTestSupport
{
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);

    private static string? connectionString;
    private static IConnectionMultiplexer? redis;

    public static void UseFixture(RedisContainerFixture fixture) => connectionString = fixture.ConnectionString;

    public static void RegisterStore(IServiceCollection services, TestClock clock)
    {
        var multiplexer = LazyRedis();
        services.AddSingleton<RedisTelemetryLastValueStore>(sp => new RedisTelemetryLastValueStore(
            new Lazy<IConnectionMultiplexer>(() => multiplexer), clock,
            sp.GetRequiredService<ILogger<RedisTelemetryLastValueStore>>())
        {
            OperationTimeout = TelemetryRedisTestSupport.OperationTimeout,
        });
        services.AddSingleton<ITelemetryLastValueStore>(sp => sp.GetRequiredService<RedisTelemetryLastValueStore>());
    }

    public static IConnectionMultiplexer LazyRedis() =>
        redis ??= ConnectionMultiplexer.Connect(connectionString ?? throw new InvalidOperationException("Redis test fixture is not configured."));
}
