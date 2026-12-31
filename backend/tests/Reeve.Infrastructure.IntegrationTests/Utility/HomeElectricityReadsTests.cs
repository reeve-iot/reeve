using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using UtilityType = Reeve.Domain.Entities.UtilityType;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class HomeElectricityReadsTests
{
    private static readonly DateTimeOffset Day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(DeviceAvailability.Online, HomeElectricityBasis.MainMeters, "")]
    [InlineData(DeviceAvailability.Offline, HomeElectricityBasis.SubMeters, "Garage")]
    public async Task A_marked_counter_that_did_not_move_is_silent_only_when_its_device_is_offline(
        DeviceAvailability garage, string basis, string silent)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_marked_counter_that_did_not_move_is_silent_only_when_its_device_is_offline) + Guid.NewGuid());
        var home = new Home(db);
        var house = home.Meter("House", MeasurementKind.CumulativeCounter, "kWh", DeviceAvailability.Online, marked: true);
        home.Reads(house, -60, 1000);
        home.Reads(house, 60, 1010);
        home.Reads(home.Meter("Garage", MeasurementKind.CumulativeCounter, "kWh", garage, marked: true), -60, 500);
        var plan = home.Plan();
        await db.SaveChangesAsync();

        var use = await home.Aggregation().GetHomeUseAsync(Guid.NewGuid(), Day, Day.AddDays(1));
        var widget = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(), Widget(Day, Day.AddDays(1)));
        var preview = await home.Preview().HistoricalPreviewAsync(Guid.NewGuid(),
            new HistoricalSensorPreviewRequest(null, null, null, true, Day, Day.AddDays(1), plan.Id));

        use.KilowattHours.Should().Be(10);
        use.Basis.Should().Be(basis);
        string.Join(",", use.SilentMains.Select(device => device.DeviceName)).Should().Be(silent);
        widget.Scope.Basis.Should().Be(basis);
        widget.Rows.Sum(row => row.Usage).Should().Be(10);
        preview.Basis.Should().Be(basis);
        preview.TotalUsage.Should().Be(10);
    }

    [Theory]
    [InlineData(1, HomeElectricityBasis.MainMeters, 0.0)]
    [InlineData(48, HomeElectricityBasis.SubMeters, 2.0)]
    public async Task A_marked_sensor_that_the_device_list_calls_silent_does_not_read_nothing_from_an_old_reading(
        int hoursUnheard, string basis, double expected)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_marked_sensor_that_the_device_list_calls_silent_does_not_read_nothing_from_an_old_reading) + Guid.NewGuid());
        var home = new Home(db);
        var house = home.Meter("House", MeasurementKind.CumulativeCounter, "kWh", DeviceAvailability.Online, marked: true,
            type: "Sensor", lastSeen: Day.AddDays(1).AddHours(-hoursUnheard));
        var plug = home.Meter("Plug", MeasurementKind.CumulativeCounter, "kWh", DeviceAvailability.Online, parent: house);
        home.Reads(house, -60, 100);
        home.Reads(plug, -60, 1);
        home.Reads(plug, 60, 3);
        await db.SaveChangesAsync();

        var use = await home.Aggregation(new FakeTimeProvider(Day.AddDays(1))).GetHomeUseAsync(Guid.NewGuid(), Day, Day.AddDays(1));

        use.Basis.Should().Be(basis);
        use.KilowattHours.Should().Be(expected);
    }

    [Theory]
    [InlineData(DeviceAvailability.Online, 0)]
    [InlineData(DeviceAvailability.Offline, 2)]
    public async Task Coverage_keeps_a_sub_meter_that_did_not_move_unless_its_device_is_offline(DeviceAvailability circuit, double covered)
    {
        await using var db = TestDbContextFactory.Create(nameof(Coverage_keeps_a_sub_meter_that_did_not_move_unless_its_device_is_offline) + Guid.NewGuid());
        var home = new Home(db);
        var house = home.Meter("House", MeasurementKind.CumulativeCounter, "kWh", DeviceAvailability.Online, marked: true);
        var middle = home.Meter("Circuit", MeasurementKind.CumulativeCounter, "kWh", circuit, parent: house);
        var plug = home.Meter("Plug", MeasurementKind.CumulativeCounter, "kWh", DeviceAvailability.Online, parent: middle);
        home.Reads(house, -60, 100);
        home.Reads(house, 60, 110);
        home.Reads(middle, -60, 50);
        home.Reads(plug, -60, 1);
        home.Reads(plug, 60, 3);
        await db.SaveChangesAsync();

        var widget = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(), Widget(Day, Day.AddDays(1)));

        widget.Scope.SumOfChildrenUsage.Should().Be(covered);
    }

    [Theory]
    [InlineData(DeviceAvailability.Online, HomeElectricityBasis.MainMeters, 24.0)]
    [InlineData(DeviceAvailability.Offline, HomeElectricityBasis.AllDevices, null)]
    public async Task A_marked_power_meter_without_a_new_reading_holds_its_last_one_while_its_device_is_online(
        DeviceAvailability availability, string basis, double? expected)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_marked_power_meter_without_a_new_reading_holds_its_last_one_while_its_device_is_online) + Guid.NewGuid());
        var home = new Home(db);
        var house = home.Meter("House", MeasurementKind.InstantaneousPower, "W", availability, marked: true);
        home.Reads(house, -60, 1000);
        await db.SaveChangesAsync();

        var use = await home.Aggregation().GetHomeUseAsync(Guid.NewGuid(), Day, Day.AddDays(1));

        use.Basis.Should().Be(basis);
        use.KilowattHours.Should().Be(expected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task The_statements_for_the_devices_added_up_do_not_grow_with_their_number(int days)
    {
        var few = await StatementsAsync(2, days);
        var many = await StatementsAsync(30, days);

        many.Should().Be(few);
    }

    private static async Task<(int HomeUse, int Widget)> StatementsAsync(int counters, int days)
    {
        var statements = new StatementCounter();
        await using var db = TestDbContextFactory.Create(nameof(StatementsAsync) + Guid.NewGuid(), interceptors: [statements]);
        var home = new Home(db);
        for (var i = 0; i < counters; i++)
        {
            var device = home.Device($"Plug {i:00}", DeviceAvailability.Online);
            db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device, "sensor.energy", "Energy", false, "watt_hour"));
            db.TelemetrySamples.AddRange(Sample(device, "sensor.energy", -60, 1000), Sample(device, "sensor.energy", 90, 4000));
        }

        await db.SaveChangesAsync();
        var (from, to) = (Day, Day.AddDays(days));

        var before = statements.Count;
        var use = await home.Aggregation().GetHomeUseAsync(Guid.NewGuid(), from, to);
        var afterUse = statements.Count;
        var widget = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(), Widget(from, to, UtilityGranularity.Day));
        var afterWidget = statements.Count;

        use.KilowattHours.Should().BeApproximately(counters * 3, 1e-9);
        widget.Rows.Sum(row => row.Usage).Should().BeApproximately(counters * 3, 1e-9);
        widget.TimeSeries.Sum(point => point.Usage).Should().BeApproximately(counters * 3, 1e-9);
        return (afterUse - before, afterWidget - afterUse);
    }

    private static UtilityAggregationRequest Widget(DateTimeOffset from, DateTimeOffset to, string granularity = "") =>
        new(["Electricity"], null, null, null, null, from, to, granularity, UtilityGroupBy.UtilityType, false);

    private static TelemetrySample Sample(Guid deviceId, string metric, int minute, double value) =>
        new(Guid.NewGuid(), deviceId, Day.AddMinutes(minute), metric, value, null, null, null, "normal");

    private sealed class Home(ReeveDbContext db)
    {
        private int added;

        public Guid Device(string name, DeviceAvailability availability, string type = "Outlet", DateTimeOffset? lastSeen = null)
        {
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0x" + Guid.NewGuid().ToString("N"), name, type, null, availability, Day);
            if (availability == DeviceAvailability.Online)
            {
                var seen = lastSeen ?? Day.AddHours(-1);
                LogicalDeviceTestBuilder.AddDeviceState(db, device, JsonDocument.Parse("{}"), seen, Day.AddDays(1));
            }

            return device.Id;
        }

        public UtilityMeter Meter(
            string name, MeasurementKind kind, string unit, DeviceAvailability availability, bool marked = false, UtilityMeter? parent = null,
            string type = "Outlet", DateTimeOffset? lastSeen = null)
        {
            var meter = new UtilityMeter(Guid.NewGuid(), name, UtilityType.Electricity, Device(name, availability, type, lastSeen), "reading", unit, kind,
                null, parent?.Id, true, null, Day.AddMinutes(added++), marked);
            db.UtilityMeters.Add(meter);
            return meter;
        }

        public void Reads(UtilityMeter meter, int minute, double value) =>
            db.TelemetrySamples.Add(Sample(meter.SourceDeviceId, meter.SourceProperty, minute, value));

        public TariffPlan Plan()
        {
            var plan = new TariffPlan(Guid.NewGuid(), "Plan", UtilityType.Electricity, "EUR", null, null, 1, Domain.Entities.TariffMode.SimpleComponents, Day);
            db.TariffPlans.Add(plan);
            return plan;
        }

        public UtilityAggregationService Aggregation(TimeProvider? time = null)
        {
            var consumption = new ConsumptionCalculationService(db, TimeProvider.System);
            return new UtilityAggregationService(db, consumption, Evaluator(consumption), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default, timeProvider: time);
        }

        public UtilityPreviewService Preview()
        {
            var consumption = new ConsumptionCalculationService(db, TimeProvider.System);
            return new UtilityPreviewService(db, Evaluator(consumption), consumption, new FormulaEngine(), new CounterUseAgreementTests.PermissiveFilter(db));
        }

        private static TariffEvaluationService Evaluator(ConsumptionCalculationService consumption) =>
            new(consumption, new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System, NullLogger<TariffEvaluationService>.Instance);
    }

    private sealed class StatementCounter : DbCommandInterceptor
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
