using System.Collections.Frozen;
using AwesomeAssertions;
using Reeve.Infrastructure.IntegrationTests.Utility;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using static Reeve.Infrastructure.IntegrationTests.Plugins.TelemetryIngestHarness;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkDeltaUsageTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);
    private const string Energy = "sensor.energy";

    [Fact]
    public async Task Identical_raw_re_sends_are_one_row_and_billed_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        await using var services = CreateProvider(db, clock);
        var (instanceId, deviceId) = SeedSensor(db, "raw-resend", At);
        db.UtilityMeters.Add(DeltaMeter(deviceId, "delta"));
        await db.SaveChangesAsync();
        await InstallDeltaUsageMetersAsync(services, db);

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            for (var i = 0; i < 3; i++)
            {
                await IngestAsync(sink, "raw-resend", """{"delta":5,"voltage":230}""");
                clock.UtcNow += TimeSpan.FromSeconds(10);
            }
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, "delta")).Should().Be(1, "a raw document cannot say which of its fields the message reported");
        (await UsageAsync(db, DeltaMeter(deviceId, "delta"))).Should().Be(5);
    }

    [Fact]
    public async Task Canonical_re_sends_without_reported_keys_are_one_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        await using var services = CreateProvider(db, clock);
        var (instanceId, deviceId) = SeedSensor(db, "canonical-resend", At);
        db.UtilityMeters.Add(DeltaMeter(deviceId, Energy));
        await db.SaveChangesAsync();
        await InstallDeltaUsageMetersAsync(services, db);

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            for (var i = 0; i < 3; i++)
            {
                await IngestCanonicalAsync(sink, Sensor("canonical-resend", energy: 5, power: 120), clock);
                clock.UtcNow += TimeSpan.FromSeconds(60);
            }
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, Energy)).Should().Be(1, "a heartbeat re-sending unchanged state is not new consumption");
    }

    [Fact]
    public async Task An_equal_delta_that_each_message_reports_is_stored_and_billed_every_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        await using var services = CreateProvider(db, clock);
        var (instanceId, deviceId) = SeedSensor(db, "reported", At);
        db.UtilityMeters.Add(DeltaMeter(deviceId, Energy));
        await db.SaveChangesAsync();
        await InstallDeltaUsageMetersAsync(services, db);

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            for (var i = 0; i < 3; i++)
            {
                await IngestCanonicalAsync(sink, Sensor("reported", energy: 5, power: 120) with { ReportedKeys = Keys(Energy) }, clock);
                clock.UtcNow += TimeSpan.FromSeconds(10);
            }
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, Energy)).Should().Be(3, "each message reported its own delta");
        (await UsageAsync(db, DeltaMeter(deviceId, Energy))).Should().Be(15);
    }

    [Fact]
    public async Task A_merged_state_that_re_sends_the_delta_with_another_reading_does_not_store_it_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        await using var services = CreateProvider(db, clock);
        var (instanceId, deviceId) = SeedSensor(db, "merged", At);
        db.UtilityMeters.Add(DeltaMeter(deviceId, Energy));
        await db.SaveChangesAsync();
        await InstallDeltaUsageMetersAsync(services, db);

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            await IngestCanonicalAsync(sink, Sensor("merged", energy: 5, power: 120) with { ReportedKeys = Keys(Energy) }, clock);
            foreach (var power in new[] { 121d, 122d, 123d })
            {
                clock.UtcNow += TimeSpan.FromSeconds(10);
                await IngestCanonicalAsync(sink, Sensor("merged", energy: 5, power: power) with { ReportedKeys = Keys("sensor.power") }, clock);
            }
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, Energy)).Should().Be(1, "only the power topic reported; the delta came from the cache");
        (await CountAsync(db, deviceId, "sensor.power")).Should().Be(4);
        (await UsageAsync(db, DeltaMeter(deviceId, Energy))).Should().Be(5);
    }

    [Fact]
    public async Task An_installed_meter_set_applies_to_the_next_reading()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        await using var services = CreateProvider(db, clock);
        var (instanceId, deviceId) = SeedSensor(db, "meter-late", At);
        var reported = Sensor("meter-late", energy: 5, power: 120) with { ReportedKeys = Keys(Energy) };
        var meters = services.GetRequiredService<SettableConfigView<UtilityMeterState>>();

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            await IngestCanonicalAsync(sink, reported, clock);

            meters.Set(new UtilityMeterState(new[] { (deviceId, Energy) }.ToFrozenSet()));
            clock.UtcNow += TimeSpan.FromSeconds(1);
            await IngestCanonicalAsync(sink, reported, clock);

            meters.Set(new UtilityMeterState(FrozenSet<(Guid, string)>.Empty));
            clock.UtcNow += TimeSpan.FromSeconds(1);
            await IngestCanonicalAsync(sink, reported, clock);
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, Energy)).Should().Be(2,
            "the reading after the meter was installed is kept; after it was removed, an unchanged value is not");
    }

    private static CanonicalContracts.SensorDevice Sensor(string externalId, double energy, double power) =>
        new(Guid.Empty, externalId, "Meter", true, null, Energy: energy, Power: power);

    private static IReadOnlySet<string> Keys(params string[] keys) => new HashSet<string>(keys, StringComparer.Ordinal);

    private static async Task IngestCanonicalAsync(InfrastructureDeviceEventSink sink, CanonicalContracts.SensorDevice state, TestClock clock)
    {
        await sink.DeviceStateChangedAsync(state.SourceId, state, "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
    }

    private static async Task<double> UsageAsync(Persistence.ReeveDbContext db, UtilityMeter meter)
    {
        var saved = await db.UtilityMeters.AsNoTracking()
            .SingleAsync(m => m.SourceDeviceId == meter.SourceDeviceId && m.SourceProperty == meter.SourceProperty);
        var clock = new FakeTimeProvider(At.AddMinutes(5));
        await StoredHours.FillAsync(db, clock);
        return (await StoredHours.UseAsync(db, clock, saved, At.AddMinutes(-1), At.AddMinutes(5))).NormalizedValue;
    }

    private static Task<int> CountAsync(Persistence.ReeveDbContext db, Guid deviceId, string metric) =>
        db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceId && t.MetricName == metric);

    private static UtilityMeter DeltaMeter(Guid deviceId, string metric) =>
        new(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, deviceId, metric, "kWh",
            Domain.Entities.MeasurementKind.DeltaUsage, null, null, true, null, At);
}
