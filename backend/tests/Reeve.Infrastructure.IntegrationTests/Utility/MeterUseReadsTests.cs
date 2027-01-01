using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class MeterUseReadsTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Day = new(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider clock = new(Day.AddHours(6).AddMinutes(20));

    private readonly string database = Guid.NewGuid().ToString("n");

    private ReeveDbContext db = null!;

    public async ValueTask InitializeAsync() => db = await TestDbContextFactory.CreateAsync(database);

    public async ValueTask DisposeAsync() => await db.DisposeAsync();

    [Fact]
    public async Task A_load_that_runs_six_minutes_a_day_totals_the_same_after_its_raw_readings_are_gone()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W", holds: false);
        for (var day = 0; day < 10; day++)
        {
            var on = Day.AddDays(day).AddHours(12);
            SeedAt(meter, on, 2000);
            SeedAt(meter, on.AddMinutes(6), 0);
        }

        await AssertTheTotalSurvivesTheRawReadings(meter, 2.0);
    }

    [Fact]
    public async Task A_steady_load_totals_the_same_after_its_raw_readings_are_gone()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W", holds: true);
        Seed(meter, (-1, 500));

        await AssertTheTotalSurvivesTheRawReadings(meter, 120);
    }

    [Fact]
    public async Task A_counter_that_was_reset_totals_the_same_after_its_raw_readings_are_gone()
    {
        var meter = Meter(MeasurementKind.CumulativeCounter, "kWh", holds: false);
        Seed(meter, (-1, 100), (48, 150), (120, 10), (192, 40));

        await AssertTheTotalSurvivesTheRawReadings(meter, 90);
    }

    [Fact]
    public async Task A_read_during_which_a_pass_closes_an_hour_counts_that_hour_once()
    {
        var meter = Meter(MeasurementKind.CumulativeCounter, "kWh", holds: false);
        Seed(meter, (1.5, 10), (5.5, 13), (6.5, 17));
        await StoredHours.FillAsync(db, clock);
        clock.Advance(TimeSpan.FromHours(1));
        await using var closer = TestDbContextFactory.Create(database, ensureFresh: false);
        var pass = new PassAfterTheLedgerIsRead(() => StoredHours.FillAsync(closer, clock));
        await using var reading = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [pass]);

        var result = await StoredHours.UseAsync(reading, clock, meter, Day, Day.AddHours(8));

        pass.Ran.Should().BeTrue();
        (await db.MeterLedgers.AsNoTracking().SingleAsync()).ClosedUntilUtc.Should().Be(Day.AddHours(7));
        result.NormalizedValue.Should().BeApproximately(7, 1e-9);
    }

    [Fact]
    public async Task A_range_that_starts_inside_a_stored_hour_and_ends_inside_the_live_one_counts_by_time()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W", holds: true);
        Seed(meter, (0, 1000));
        await StoredHours.FillAsync(db, clock);

        var result = await StoredHours.UseAsync(db, clock, meter, Day.AddHours(2.5), Day.AddHours(6).AddMinutes(10));

        result.NormalizedValue.Should().BeApproximately(3.5 + 1 / 6.0, 1e-9);
    }

    [Fact]
    public async Task A_delta_reading_made_a_minute_ago_counts_in_full()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh", holds: false);
        await StoredHours.FillAsync(db, clock);
        Seed(meter, (6 + 19 / 60.0, 2));
        await db.SaveChangesAsync();

        var result = await StoredHours.UseAsync(db, clock, meter, Day, Day.AddDays(1));

        result.NormalizedValue.Should().Be(2);
    }

    [Fact]
    public async Task A_meter_whose_history_is_not_stored_yet_says_so()
    {
        var meter = Meter(MeasurementKind.CumulativeCounter, "kWh", holds: false);
        Seed(meter, (1, 10), (2, 12));
        await db.SaveChangesAsync();

        var result = await StoredHours.UseAsync(db, clock, meter, Day, Day.AddDays(1));

        result.Flags.Should().Equal(UsageQualityFlag.HistoryPending);
        result.Measured.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(2, 6)]
    [InlineData(6, 24)]
    public async Task A_counter_without_a_meter_reads_as_a_meter_on_it_does(int fromHour, int toHour)
    {
        var device = Device(holds: false);
        var deviceless = UtilityMeter.ForDeviceCounter(device, "Plug", "energy", null);
        var meter = new UtilityMeter(Guid.NewGuid(), "Plug", Domain.Entities.UtilityType.Electricity, device, "energy",
            deviceless.Unit, MeasurementKind.CumulativeCounter, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        Seed(meter, (-1, 1000), (1.5, 3000), (3.5, 100), (5.5, 600), (6.1, 900));
        await StoredHours.FillAsync(db, clock);
        var (from, to) = (Day.AddHours(fromHour), Day.AddHours(toHour));

        var stored = await StoredHours.UseAsync(db, clock, meter, from, to);
        var read = (await StoredHours.Reader(db, clock).ReadCountersAsync([deviceless], from, to, CancellationToken.None))
            [deviceless.Id].In(from, to);

        read.NormalizedValue.Should().BeApproximately(stored.NormalizedValue, 1e-9);
        read.Flags.Should().Equal(stored.Flags);
        read.Measured.Should().Be(stored.Measured);
    }

    private async Task AssertTheTotalSurvivesTheRawReadings(UtilityMeter meter, double expectedKwh)
    {
        clock.SetUtcNow(Day.AddDays(13));
        await StoredHours.FillAsync(db, clock);

        var before = await TotalAsync(meter);
        await db.TelemetrySamples.ExecuteDeleteAsync();
        clock.Advance(TimeSpan.FromDays(1));
        await StoredHours.FillAsync(db, clock);
        var after = await TotalAsync(meter);

        before.Total.Should().BeApproximately(expectedKwh, 1e-9);
        before.Buckets.Should().BeApproximately(before.Total, 1e-9);
        after.Total.Should().Be(before.Total);
        after.Buckets.Should().Be(before.Buckets);
    }

    private async Task<(double Total, double Buckets)> TotalAsync(UtilityMeter meter)
    {
        var aggregation = new UtilityAggregationService(db, StoredHours.Reader(db, clock), Substitute.For<ITariffEvaluationService>(),
            new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);
        var response = await aggregation.GetAggregationAsync(Guid.NewGuid(), new UtilityAggregationRequest(
            ["Electricity"], [meter.Id], null, null, null, Day, Day.AddDays(10), UtilityGranularity.Day, UtilityGroupBy.Meter, false));
        return (response.Rows.Single().Usage, response.TimeSeries.Sum(point => point.Usage));
    }

    private Guid Device(bool holds)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "0x" + Guid.NewGuid().ToString("N")[..8], "Plug", "Outlet", null, DeviceAvailability.Online, Day);
        if (holds)
        {
            LogicalDeviceTestBuilder.AddDeviceState(db, device, JsonDocument.Parse("{}"), Day, Day);
        }

        return device.Id;
    }

    private UtilityMeter Meter(MeasurementKind kind, string unit, bool holds)
    {
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, Device(holds), "reading",
            unit, kind, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        return meter;
    }

    private void Seed(UtilityMeter meter, params (double Hour, double Value)[] readings)
    {
        foreach (var (hour, value) in readings) SeedAt(meter, Day.AddHours(hour), value);
    }

    private void SeedAt(UtilityMeter meter, DateTimeOffset at, double value) =>
        db.TelemetrySamples.Add(new TelemetrySample(
            Guid.NewGuid(), meter.SourceDeviceId, at, meter.SourceProperty, value, null, null, null, "normal"));

    private sealed class PassAfterTheLedgerIsRead(Func<Task> pass) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains("meter_ledgers", StringComparison.Ordinal))
            {
                Ran = true;
                await pass();
            }

            return result;
        }
    }
}
