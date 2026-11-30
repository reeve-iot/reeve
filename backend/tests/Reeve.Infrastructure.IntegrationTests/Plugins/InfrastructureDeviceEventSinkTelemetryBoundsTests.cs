using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using AwesomeAssertions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkTelemetryBoundsTests
{
    public InfrastructureDeviceEventSinkTelemetryBoundsTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 9, 10, 12, 41, 39, TimeSpan.Zero);

    [Fact]
    public async Task An_over_long_text_value_is_truncated_and_its_neighbours_still_commit()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-overlong", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var overlong = new string('x', TelemetrySample.MaxTextValueLength + 137);
        var payload = $$"""{"status":"{{overlong}}","temperature":21.5,"mode":"heat"}""";

        await using (var sink = CreateSink(provider, instanceId, clock))
        {
            await sink.DeviceStateChangedAsync("sensor-overlong", payload, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var rows = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == deviceId)
            .ToDictionaryAsync(t => t.MetricName);

        rows.Keys.Should().BeEquivalentTo(["status", "temperature", "mode"],
            "one over-long value must not cost its batch neighbours their rows");
        rows["status"].TextValue.Should().HaveLength(TelemetrySample.MaxTextValueLength)
            .And.Be(overlong[..TelemetrySample.MaxTextValueLength]);
        rows["temperature"].NumericValue.Should().Be(21.5);
        rows["mode"].TextValue.Should().Be("heat");
    }

    [Fact]
    public async Task An_over_long_metric_name_is_skipped_and_its_neighbours_still_commit()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-longname", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var longName = new string('n', TelemetrySample.MaxMetricNameLength + 1);
        var payload = $$"""{"{{longName}}":1,"temperature":19.5}""";

        await using (var sink = CreateSink(provider, instanceId, clock))
        {
            await sink.DeviceStateChangedAsync("sensor-longname", payload, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var names = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == deviceId)
            .Select(t => t.MetricName)
            .ToListAsync();

        names.Should().BeEquivalentTo(["temperature"],
            "the unnameable sample is dropped on its own, never by failing the batch it shared");
    }

    [Fact]
    public async Task A_refused_sample_does_not_suppress_the_same_metric_when_the_producer_recovers()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-recovers", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var overlong = new string('y', TelemetrySample.MaxTextValueLength + 40);

        await using (var sink = CreateSink(provider, instanceId, clock))
        {
            await sink.DeviceStateChangedAsync("sensor-recovers", $$"""{"status":"{{overlong}}"}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            await sink.DeviceStateChangedAsync("sensor-recovers", """{"status":"idle"}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        var values = await db.TelemetrySamples
            .Where(t => t.LogicalDeviceId == deviceId && t.MetricName == "status")
            .Select(t => t.TextValue)
            .ToListAsync();

        values.Should().BeEquivalentTo([overlong[..TelemetrySample.MaxTextValueLength], "idle"]);
    }

    [Fact]
    public async Task An_over_deep_state_payload_is_skipped_and_the_next_well_formed_one_still_lands()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "sensor-deep", "Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();
        var sourceId = device.Sources.Single().Id;

        var overDeep = string.Concat(Enumerable.Repeat("{\"a\":", 40)) + "1" + new string('}', 40);

        await using (var sink = CreateSink(provider, instanceId, clock))
        {
            await sink.DeviceStateChangedAsync("sensor-deep", overDeep, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();

            db.ChangeTracker.Clear();
            (await db.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == sourceId))
                .Should().BeFalse("an over-deep payload is refused before anything is stored");

            await sink.DeviceStateChangedAsync("sensor-deep", """{"temperature":20.5}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        db.ChangeTracker.Clear();
        (await db.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == sourceId))
            .Should().BeTrue("a refused payload costs only itself, not the source's later states");
        (await db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId).Select(t => t.MetricName).ToListAsync())
            .Should().BeEquivalentTo(["temperature"]);
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId, TestClock clock)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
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
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}
