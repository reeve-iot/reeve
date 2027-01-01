using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility.Hours;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class MeterHoursStepTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Day = new(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider clock = new(Day.AddHours(6).AddMinutes(20));

    private readonly string database = Guid.NewGuid().ToString("n");

    private ReeveDbContext db = null!;

    public async ValueTask InitializeAsync() => db = await TestDbContextFactory.CreateAsync(database);

    public async ValueTask DisposeAsync() => await db.DisposeAsync();

    [Fact]
    public async Task A_first_fill_from_raw_readings_writes_every_hour_up_to_the_last_closed_one()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12), (3.5, 15));

        var outcome = await RunStepAsync(db);

        outcome.Should().Be(new StepOutcome.Done(NextIn: TimeSpan.FromMinutes(50)));
        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 3.0), (4, 0.0), (5, 0.0));
        (await LedgerAsync(meter)).ClosedUntilUtc.Should().Be(At(6));
    }

    [Fact]
    public async Task The_closing_pass_writes_each_hour_once()
    {
        var meter = await FilledCounterAsync();

        await RunStepAsync(db);
        await RunStepAsync(db);

        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 3.0), (4, 0.0), (5, 0.0), (6, 3.0));
        var ledger = await LedgerAsync(meter);
        ledger.ClosedUntilUtc.Should().Be(At(7));
        ledger.LastValue.Should().Be(18);
    }

    [Fact]
    public async Task Two_passes_that_read_the_same_state_and_write_at_the_same_time_write_once()
    {
        var meter = await FilledCounterAsync();
        await using var other = await SameDatabaseAsync();
        var first = Pass(db);
        var second = Pass(other);
        var firstPlan = await first.PlanAsync(clock.GetUtcNow(), CancellationToken.None);
        var secondPlan = await second.PlanAsync(clock.GetUtcNow(), CancellationToken.None);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await first.WriteAsync(firstPlan.Moves, CancellationToken.None);
        var late = second.WriteAsync(secondPlan.Moves, CancellationToken.None);
        await UntilWaitingOnALockAsync(late);
        await transaction.CommitAsync();
        await late.WaitAsync(TimeSpan.FromSeconds(30));

        secondPlan.Moves.Should().ContainSingle();
        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 3.0), (4, 0.0), (5, 0.0), (6, 3.0));
    }

    [Fact]
    public async Task A_pass_cancelled_before_its_write_leaves_nothing_and_the_next_one_completes_it()
    {
        var meter = await FilledCounterAsync();
        var pass = Pass(db);
        var plan = await pass.PlanAsync(clock.GetUtcNow(), CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await pass.Awaiting(write => write.WriteAsync(plan.Moves, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await HoursAsync(meter)).Should().HaveCount(5);
        (await LedgerAsync(meter)).ClosedUntilUtc.Should().Be(At(6));
        await RunStepAsync(db);
        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 3.0), (4, 0.0), (5, 0.0), (6, 3.0));
    }

    [Fact]
    public async Task A_silent_power_meter_waits_for_two_days_and_is_then_closed()
    {
        var meter = await MeterAsync(
            MeasurementKind.InstantaneousPower, "W", DeviceAvailability.Offline, lastReport: 3.5, readings: [(1.5, 1000)]);

        await RunStepAsync(db);
        clock.Advance(TimeSpan.FromDays(1));
        await RunStepAsync(db);

        (await HoursAsync(meter)).Should().Equal((1, 0.5), (2, 1.0));
        (await LedgerAsync(meter)).ClosedUntilUtc.Should().Be(At(3));

        clock.Advance(TimeSpan.FromDays(1.5));
        await RunStepAsync(db);

        (await HoursAsync(meter)).Should().Equal((1, 0.5), (2, 1.0), (3, 0.5));
        (await LedgerAsync(meter)).ClosedUntilUtc.Should().Be(ClosingTime.CloseTo(clock.GetUtcNow()));
    }

    [Fact]
    public async Task A_first_fill_estimates_the_hours_that_only_the_aggregate_still_holds()
    {
        var meter = await CounterAsync((-71.5, 100), (-70.5, 104), (1.5, 110), (2.5, 111));
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        await db.TelemetrySamples.Where(sample => sample.RecordedAtUtc < Day).ExecuteDeleteAsync();

        await RunStepAsync(db);

        var hours = await RowsAsync(meter);
        hours.Where(hour => hour.Use != 0).Select(hour => (Hour(hour.HourUtc), hour.Use, hour.Marks))
            .Should().Equal(
                (-71, 4.0, MeterHourMarks.Estimated),
                (1, 6.0, MeterHourMarks.None),
                (2, 1.0, MeterHourMarks.None));
        hours.Where(hour => hour.HourUtc < At(1)).Should().OnlyContain(hour => hour.Marks == MeterHourMarks.Estimated);
        hours.Select(hour => Hour(hour.HourUtc)).Should().Equal(Enumerable.Range(-72, 78));
    }

    [Fact]
    public async Task A_changed_source_keeps_the_hours_before_its_first_one()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12), (3.5, 15));
        await RunStepAsync(db);
        var replacement = await DeviceAsync(DeviceAvailability.Online, lastReport: 5.5);
        Seed(replacement, "outlet.energy", (4.5, 500), (5.5, 503));
        meter.ReadFrom(replacement, clock.GetUtcNow());
        await db.SaveChangesAsync();

        await RunStepAsync(db);

        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 3.0), (4, 0.0), (5, 3.0));
        (await LedgerAsync(meter)).SourceDeviceId.Should().Be(replacement);
    }

    [Fact]
    public async Task Two_first_fills_of_one_meter_at_the_same_time_write_it_once()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12), (3.5, 15));
        var source = SourceOf(meter);
        await using var other = await SameDatabaseAsync();

        await Task.WhenAll(
            new FirstFill(db).FillAsync(source, new Held.Now(), clock.GetUtcNow(), CancellationToken.None),
            new FirstFill(other).FillAsync(source, new Held.Now(), clock.GetUtcNow(), CancellationToken.None));

        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 3.0), (4, 0.0), (5, 0.0));
    }

    [Fact]
    public async Task A_first_fill_that_fails_leaves_nothing_of_that_meter_and_does_not_stop_the_others()
    {
        var failing = await CounterAsync((1.5, 10), (2.5, 12));
        var filled = await CounterAsync((1.5, 10), (2.5, 12));
        await using var broken = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [new RefusedHours(failing.Id)]);

        await FluentActions.Awaiting(() => RunStepAsync(broken))
            .Should().ThrowAsync<AggregateException>().WithMessage($"*{failing.Id}*");

        (await HoursAsync(failing)).Should().BeEmpty();
        (await db.MeterLedgers.AsNoTracking().AnyAsync(ledger => ledger.MeterId == failing.Id)).Should().BeFalse();
        (await HoursAsync(filled)).Should().HaveCount(5);

        await RunStepAsync(db);

        (await HoursAsync(failing)).Should().HaveCount(5);
    }

    [Fact]
    public async Task Readings_that_arrive_hours_after_their_hours_were_closed_count_from_the_first_open_hour()
    {
        var meter = await MeterAsync(
            MeasurementKind.InstantaneousPower, "W", DeviceAvailability.Online, lastReport: 1.5, readings: [(1.5, 1000)]);
        await RunStepAsync(db);
        Seed(meter.SourceDeviceId, meter.SourceProperty, (2.5, 2000), (3.5, 3000));
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));

        await RunStepAsync(db);

        (await HoursAsync(meter)).Should().Equal((1, 0.5), (2, 1.0), (3, 1.0), (4, 1.0), (5, 1.0), (6, 3.0));
        (await LedgerAsync(meter)).LastValue.Should().Be(3000);
    }

    [Fact]
    public async Task A_fill_planned_for_a_source_the_meter_no_longer_has_writes_nothing()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12), (3.5, 15));
        var planned = SourceOf(meter);
        var replacement = await DeviceAsync(DeviceAvailability.Online, lastReport: 5.5);
        Seed(replacement, "outlet.energy", (4.5, 500), (5.5, 503));
        meter.ReadFrom(replacement, clock.GetUtcNow());
        await db.SaveChangesAsync();
        await RunStepAsync(db);

        await new FirstFill(db).FillAsync(planned, new Held.Now(), clock.GetUtcNow(), CancellationToken.None);

        (await HoursAsync(meter)).Should().Equal((4, 0.0), (5, 3.0));
        (await LedgerAsync(meter)).SourceDeviceId.Should().Be(replacement);
    }

    [Fact]
    public async Task A_fill_for_a_deleted_meter_writes_nothing()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12));
        var planned = SourceOf(meter);
        db.UtilityMeters.Remove(meter);
        await db.SaveChangesAsync();

        await new FirstFill(db).FillAsync(planned, new Held.Now(), clock.GetUtcNow(), CancellationToken.None);

        (await db.MeterHours.AsNoTracking().CountAsync()).Should().Be(0);
        (await db.MeterLedgers.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_a_meter_deletes_its_hours_and_its_ledger()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12));
        await RunStepAsync(db);

        db.UtilityMeters.Remove(meter);
        await db.SaveChangesAsync();

        (await db.MeterHours.AsNoTracking().CountAsync()).Should().Be(0);
        (await db.MeterLedgers.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Two_meters_on_one_series_each_get_its_full_use_in_a_pass()
    {
        var first = await CounterAsync((1.5, 10), (2.5, 12));
        var second = new UtilityMeter(Guid.NewGuid(), "Plug again", UtilityType.Electricity, first.SourceDeviceId,
            first.SourceProperty, first.Unit, first.MeasurementKind, null, null, true, null, Day);
        db.UtilityMeters.Add(second);
        await db.SaveChangesAsync();
        await RunStepAsync(db);
        Seed(first.SourceDeviceId, first.SourceProperty, (6.5, 18));
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));

        await RunStepAsync(db);

        foreach (var meter in new[] { first, second })
        {
            (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0), (3, 0.0), (4, 0.0), (5, 0.0), (6, 6.0));
        }
    }

    [Fact]
    public async Task A_first_fill_of_a_delta_meter_takes_its_older_hours_from_the_aggregate_as_estimates()
    {
        var meter = await MeterAsync(
            MeasurementKind.DeltaUsage, "kWh", DeviceAvailability.Online, lastReport: 1.5,
            readings: [(-71.5, 3), (-71.4, 4), (-70.5, 5), (1.5, 2)]);
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        await db.TelemetrySamples.Where(sample => sample.RecordedAtUtc < Day).ExecuteDeleteAsync();

        await RunStepAsync(db);

        (await RowsAsync(meter)).Where(hour => hour.Use != 0).Select(hour => (Hour(hour.HourUtc), hour.Use, hour.Marks))
            .Should().Equal(
                (-72, 7.0, MeterHourMarks.Estimated),
                (-71, 5.0, MeterHourMarks.Estimated),
                (1, 2.0, MeterHourMarks.None));
    }

    [Fact]
    public async Task A_late_reading_counts_only_when_it_is_at_most_two_days_older_than_the_first_open_hour()
    {
        var meter = await MeterAsync(
            MeasurementKind.DeltaUsage, "kWh", DeviceAvailability.Online, lastReport: 5.5, readings: [(-100, 1)]);
        await RunStepAsync(db);
        Seed(meter.SourceDeviceId, meter.SourceProperty, (-42.01, 100), (-41.99, 7));
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));

        await RunStepAsync(db);

        (await HoursAsync(meter)).Single(hour => hour.Hour == 6).Use.Should().Be(7);
    }

    [Fact]
    public async Task A_meter_closed_ahead_of_the_clock_fails_the_step_after_the_other_meters_were_counted()
    {
        var ahead = await CounterAsync((1.5, 10), (2.5, 12));
        var other = await CounterAsync((1.5, 10), (2.5, 12));
        await RunStepAsync(db);
        await db.MeterLedgers.Where(ledger => ledger.MeterId == ahead.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(ledger => ledger.ClosedUntilUtc, At(30)));
        var pending = await CounterAsync((1.5, 10), (2.5, 12));
        Seed(other.SourceDeviceId, other.SourceProperty, (6.5, 18));
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));

        await FluentActions.Awaiting(() => RunStepAsync(db))
            .Should().ThrowAsync<AggregateException>()
            .WithMessage($"*{ahead.Id} is closed until {At(30):u}*another unit*");

        (await HoursAsync(other)).Should().Equal((1, 0.0), (2, 2.0), (3, 0.0), (4, 0.0), (5, 0.0), (6, 6.0));
        (await HoursAsync(pending)).Should().HaveCount(6);
        (await LedgerAsync(ahead)).ClosedUntilUtc.Should().Be(At(30));
    }

    [Fact]
    public async Task A_refill_without_any_reading_removes_the_hours_from_its_new_end_on()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12), (3.5, 15));
        await RunStepAsync(db);
        var replacement = await DeviceAsync(DeviceAvailability.Online, lastReport: 3.5);
        meter.ReadFrom(replacement, clock.GetUtcNow());
        await db.SaveChangesAsync();
        clock.AdjustTime(At(3.5));

        await RunStepAsync(db);

        (await HoursAsync(meter)).Should().Equal((1, 0.0), (2, 2.0));
        (await LedgerAsync(meter)).ClosedUntilUtc.Should().Be(At(3));
    }

    [Fact]
    public async Task The_closing_pass_sends_the_same_number_of_statements_for_one_meter_and_for_thirty()
    {
        var one = await StatementsOfAPassAsync(1);
        var thirty = await StatementsOfAPassAsync(30);

        thirty.Should().Be(one);
    }

    private async Task<int> StatementsOfAPassAsync(int meters)
    {
        await db.UtilityMeters.ExecuteDeleteAsync();
        clock.AdjustTime(Day.AddHours(6).AddMinutes(20));
        var seeded = new List<UtilityMeter>();
        for (var i = 0; i < meters; i++) seeded.Add(await CounterAsync((1.5, 10), (2.5, 12)));
        await RunStepAsync(db);
        foreach (var meter in seeded) Seed(meter.SourceDeviceId, meter.SourceProperty, (6.5, 18));
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));

        var counter = new CommandCounter();
        await using var counted = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [counter]);
        var pass = Pass(counted);
        var plan = await pass.PlanAsync(clock.GetUtcNow(), CancellationToken.None);
        await pass.WriteAsync(plan.Moves, CancellationToken.None);

        plan.Moves.Should().HaveCount(meters);
        return counter.Total;
    }

    private static DateTimeOffset At(double hour) => Day.AddHours(hour);

    private static int Hour(DateTimeOffset at) => (int)(at - Day).TotalHours;

    private static MeterSource SourceOf(UtilityMeter meter) =>
        new(meter.Id, meter.SourceDeviceId, meter.SourceProperty, meter.Unit, meter.MeasurementKind);

    private static ClosingPass Pass(ReeveDbContext context) =>
        new(context, new HeldUntilReader(context, new AutomationFreshnessOptions()));

    private Task<StepOutcome> RunStepAsync(ReeveDbContext context) =>
        new MeterHoursStep(context, clock, Options.Create(new AutomationFreshnessOptions())).RunAsync(CancellationToken.None);

    private Task<ReeveDbContext> SameDatabaseAsync() => TestDbContextFactory.CreateAsync(database, ensureFresh: false);

    private async Task<UtilityMeter> FilledCounterAsync()
    {
        var meter = await CounterAsync((1.5, 10), (2.5, 12), (3.5, 15));
        await RunStepAsync(db);
        Seed(meter.SourceDeviceId, meter.SourceProperty, (6.5, 18));
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));
        return meter;
    }

    private Task<UtilityMeter> CounterAsync(params (double Hour, double Value)[] readings) =>
        MeterAsync(MeasurementKind.CumulativeCounter, "kWh", DeviceAvailability.Online, lastReport: readings[^1].Hour, readings);

    private async Task<UtilityMeter> MeterAsync(
        MeasurementKind kind,
        string unit,
        DeviceAvailability availability,
        double lastReport,
        (double Hour, double Value)[] readings)
    {
        var deviceId = await DeviceAsync(availability, lastReport);
        var meter = new UtilityMeter(Guid.NewGuid(), "Plug", UtilityType.Electricity, deviceId, "outlet.energy", unit, kind,
            null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        Seed(deviceId, meter.SourceProperty, readings);
        await db.SaveChangesAsync();
        return meter;
    }

    private async Task<Guid> DeviceAsync(DeviceAvailability availability, double lastReport)
    {
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, deviceId.ToString("n"), "Plug", "Outlet", null, availability, Day.AddDays(-10));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.Sources.Single().Id, JsonDocument.Parse("{}"), At(lastReport), lastSeenAtUtc: At(lastReport)));
        await db.SaveChangesAsync();
        return deviceId;
    }

    private void Seed(Guid deviceId, string property, params (double Hour, double Value)[] readings) =>
        db.TelemetrySamples.AddRange(readings.Select(reading => new TelemetrySample(
            Guid.NewGuid(), deviceId, At(reading.Hour), property, reading.Value, null, null, "kWh", "normal")));

    private Task<List<MeterHour>> RowsAsync(UtilityMeter meter) =>
        db.MeterHours.AsNoTracking().Where(hour => hour.MeterId == meter.Id).OrderBy(hour => hour.HourUtc).ToListAsync();

    private async Task<(int Hour, double Use)[]> HoursAsync(UtilityMeter meter) =>
        [.. (await RowsAsync(meter)).Select(hour => (Hour(hour.HourUtc), Math.Round(hour.Use, 9)))];

    private Task<MeterLedger> LedgerAsync(UtilityMeter meter) =>
        db.MeterLedgers.AsNoTracking().SingleAsync(ledger => ledger.MeterId == meter.Id);

    private async Task UntilWaitingOnALockAsync(Task waiting)
    {
        await using var probe = await SameDatabaseAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await probe.Database.SqlQuery<int>(
                   $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
               .SingleAsync(limit.Token) == 0)
        {
            waiting.IsCompleted.Should().BeFalse("the second write has to wait for the first one");
        }
    }

    private sealed class RefusedHours(Guid meterId) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO utility.meter_hours", StringComparison.Ordinal)
            && command.Parameters.OfType<NpgsqlParameter>().Any(parameter => Equals(parameter.Value, meterId))
                ? throw new InvalidOperationException("The hours are refused.")
                : new ValueTask<InterceptionResult<int>>(result);
    }
}
