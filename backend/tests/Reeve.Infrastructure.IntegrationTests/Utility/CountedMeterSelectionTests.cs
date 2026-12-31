using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Utility;
using UtilityType = Reeve.Domain.Entities.UtilityType;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;
using TariffMode = Reeve.Domain.Entities.TariffMode;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class CountedMeterSelectionTests
{
    private static readonly DateTimeOffset From = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddDays(1);

    [Theory]
    [InlineData("device")]
    [InlineData("location")]
    public async Task A_device_or_location_preview_counts_only_included_meters_of_the_plan_type_and_not_a_sub_meter_of_a_selected_meter(string scope)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_device_or_location_preview_counts_only_included_meters_of_the_plan_type_and_not_a_sub_meter_of_a_selected_meter) + scope + Guid.NewGuid());
        var home = AddHome(db);
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 10);
        home.Meter("Plug", UtilityType.Electricity, home.Room, parent: main, included: true, usage: 4);
        home.Meter("Water", UtilityType.Water, home.Room, parent: null, included: true, usage: 3);
        home.Meter("Excluded", UtilityType.Electricity, home.Room, parent: null, included: false, usage: 2);
        var plan = home.Plan("usage", measured: [("usage", null)]);
        await db.SaveChangesAsync();

        var request = scope == "device"
            ? new HistoricalSensorPreviewRequest(null, home.Device, null, false, From, To, plan.Id)
            : new HistoricalSensorPreviewRequest(null, null, home.Room, false, From, To, plan.Id);
        var result = await home.Preview().HistoricalPreviewAsync(Guid.NewGuid(), request);

        result.TotalUsage.Should().Be(10);
        result.EstimatedCost.Should().Be(10, "only the main meter is priced");
    }

    [Fact]
    public async Task A_sub_meter_whose_parent_is_outside_the_selected_location_is_counted()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_sub_meter_whose_parent_is_outside_the_selected_location_is_counted) + Guid.NewGuid());
        var home = AddHome(db);
        var office = home.AddRoom("Office");
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 10);
        home.Meter("Desk", UtilityType.Electricity, office, parent: main, included: true, usage: 4);
        var plan = home.Plan("usage", measured: [("usage", null)]);
        await db.SaveChangesAsync();

        var result = await home.Preview().HistoricalPreviewAsync(Guid.NewGuid(),
            new HistoricalSensorPreviewRequest(null, null, office, false, From, To, plan.Id));

        result.TotalUsage.Should().Be(4);
        result.EstimatedCost.Should().Be(4);
    }

    [Theory]
    [InlineData("ev * ev_rate", "room preview", 8)]
    [InlineData("ev * ev_rate", "whole-home preview", 8)]
    [InlineData("ev * ev_rate", "widget", 8)]
    [InlineData("(main - ev) * rate + ev * ev_rate", "room preview", 14)]
    [InlineData("(main - ev) * rate + ev * ev_rate", "whole-home preview", 14)]
    [InlineData("(main - ev) * rate + ev * ev_rate", "widget", 14)]
    public async Task A_variable_mapped_to_a_sub_meter_is_priced_while_its_parent_is_selected(string expression, string path, double expectedCost)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_variable_mapped_to_a_sub_meter_is_priced_while_its_parent_is_selected) + Guid.NewGuid());
        var home = AddHome(db);
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 10);
        var ev = home.Meter("Charger", UtilityType.Electricity, home.Room, parent: main, included: true, usage: 4);
        var plan = home.Plan(expression, measured: [("main", main), ("ev", ev)], constants: [("rate", 1), ("ev_rate", 2)]);
        await db.SaveChangesAsync();

        double cost;
        if (path == "widget")
        {
            var widget = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(), Home.Widget(plan, UtilityGroupBy.UtilityType));
            widget.Rows.Sum(r => r.EstimatedTotalCost).Should().Be(expectedCost);
            cost = widget.EstimatedTotalCost;
        }
        else
        {
            var preview = await home.Preview().HistoricalPreviewAsync(Guid.NewGuid(), path == "room preview"
                ? new HistoricalSensorPreviewRequest(null, null, home.Room, false, From, To, plan.Id)
                : new HistoricalSensorPreviewRequest(null, null, null, true, From, To, plan.Id));
            preview.TotalUsage.Should().Be(10, "the charger is behind the main meter");
            preview.DataQuality.Warnings.Should().NotContain(w => w.Contains("No meter resolved"));
            cost = preview.EstimatedCost;
        }

        cost.Should().Be(expectedCost);
    }

    [Theory]
    [InlineData("room preview")]
    [InlineData("widget")]
    public async Task A_meter_is_not_counted_again_when_a_meter_further_up_its_chain_is_selected(string path)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_meter_is_not_counted_again_when_a_meter_further_up_its_chain_is_selected) + Guid.NewGuid());
        var home = AddHome(db);
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 10);
        var circuit = home.Meter("Circuit", UtilityType.Electricity, home.Room, parent: main, included: false, usage: 6);
        home.Meter("Plug", UtilityType.Electricity, home.Room, parent: circuit, included: true, usage: 4);
        var plan = home.Plan("usage", measured: [("usage", null)]);
        await db.SaveChangesAsync();

        if (path == "widget")
        {
            var widget = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(), Home.Widget(plan, UtilityGroupBy.UtilityType));
            widget.Rows.Sum(r => r.Usage).Should().Be(10);
            widget.EstimatedTotalCost.Should().Be(10);
        }
        else
        {
            var preview = await home.Preview().HistoricalPreviewAsync(Guid.NewGuid(),
                new HistoricalSensorPreviewRequest(null, null, home.Room, false, From, To, plan.Id));
            preview.TotalUsage.Should().Be(10);
            preview.EstimatedCost.Should().Be(10);
        }
    }

    [Fact]
    public async Task A_meter_under_a_parent_of_another_utility_type_stays_in_its_own_row_and_in_its_whole_home_preview()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_meter_under_a_parent_of_another_utility_type_stays_in_its_own_row_and_in_its_whole_home_preview) + Guid.NewGuid());
        var home = AddHome(db);
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 10);
        home.Meter("Tap", UtilityType.Water, home.Room, parent: main, included: true, usage: 3);
        var plan = home.Plan("usage", measured: [("usage", null)]);
        var waterPlan = home.Plan("usage", measured: [("usage", null)], type: UtilityType.Water);
        await db.SaveChangesAsync();

        var preview = await home.Preview().HistoricalPreviewAsync(Guid.NewGuid(),
            new HistoricalSensorPreviewRequest(null, null, null, true, From, To, waterPlan.Id));
        preview.TotalUsage.Should().Be(3);
        preview.EstimatedCost.Should().Be(3);

        var result = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(),
            Home.Widget(plan, UtilityGroupBy.UtilityType, types: ["Electricity", "Water"]));

        result.Rows.Should().ContainSingle(r => r.UtilityType == "Water").Which.Usage.Should().Be(3);
        result.Rows.Should().ContainSingle(r => r.UtilityType == "Electricity").Which.Usage.Should().Be(10);
    }

    [Theory]
    [InlineData(UtilityGroupBy.Room)]
    [InlineData(UtilityGroupBy.Meter)]
    public async Task A_breakdown_row_counts_its_own_meters_and_the_total_counts_the_home_once(string groupBy)
    {
        await using var db = TestDbContextFactory.Create(nameof(A_breakdown_row_counts_its_own_meters_and_the_total_counts_the_home_once) + groupBy + Guid.NewGuid());
        var home = AddHome(db);
        var office = home.AddRoom("Office");
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 10);
        var plug = home.Meter("Plug", UtilityType.Electricity, office, parent: main, included: true, usage: 4);
        var plan = home.Plan("usage", measured: [("usage", null)]);
        await db.SaveChangesAsync();

        var result = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(),
            Home.Widget(plan, groupBy, meterIds: [main.Id, plug.Id]));

        result.Rows.Select(r => (r.Usage, r.EstimatedTotalCost)).Should().BeEquivalentTo([(10.0, 10.0), (4.0, 4.0)]);
        result.EstimatedTotalCost.Should().Be(10, "the plug is part of the main meter's use");
    }

    [Fact]
    public async Task The_aggregation_total_counts_a_main_meter_once_and_not_again_through_its_sub_meter()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_aggregation_total_counts_a_main_meter_once_and_not_again_through_its_sub_meter) + Guid.NewGuid());
        var home = AddHome(db);
        var main = home.Meter("Main", UtilityType.Electricity, home.Room, parent: null, included: true, marked: true, usage: 0);
        var plug = home.Meter("Plug", UtilityType.Electricity, home.Room, parent: main, included: true, usage: 0);
        db.TelemetrySamples.AddRange(
            Sample(home.Device, main.SourceProperty, 10, 6), Sample(home.Device, main.SourceProperty, 70, 4),
            Sample(home.Device, plug.SourceProperty, 20, 3), Sample(home.Device, plug.SourceProperty, 80, 1));
        var plan = home.Plan("usage", measured: [("usage", null)]);
        await db.SaveChangesAsync();

        var result = await home.Aggregation().GetAggregationAsync(Guid.NewGuid(),
            new UtilityAggregationRequest(["Electricity"], null, null, null, plan.Id, From, From.AddHours(3), UtilityGranularity.Hour, UtilityGroupBy.UtilityType, false));

        result.Rows.Sum(r => r.Usage).Should().Be(10);
        result.EstimatedTotalCost.Should().Be(10, "only the main meter is priced");
        result.TimeSeries.Select(p => p.Usage).Should().Equal(6, 4, 0);
        result.TimeSeries.Sum(p => p.EstimatedCost).Should().BeApproximately(10, 1e-9);
        result.Scope.CoveragePercentage.Should().Be(40, "the sub-meter still measures part of the main meter");
    }

    private static TelemetrySample Sample(Guid deviceId, string metric, int minute, double value) =>
        new(Guid.NewGuid(), deviceId, From.AddMinutes(minute), metric, value, null, null, null, "normal");

    private static Home AddHome(ReeveDbContext db)
    {
        var room = Guid.NewGuid();
        db.Rooms.Add(new Room(room, SeedIds.HomeId, "Utility " + room, 1, null, From));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0x" + room.ToString("N"), "Panel", "Meter", room, DeviceAvailability.Online, From);
        return new Home(db, room, device.Id);
    }

    private sealed class Home(ReeveDbContext db, Guid room, Guid device)
    {
        public Guid Room { get; } = room;
        public Guid Device { get; } = device;

        public Guid AddRoom(string name)
        {
            var id = Guid.NewGuid();
            db.Rooms.Add(new Room(id, SeedIds.HomeId, name + " " + id, 2, null, From));
            return id;
        }

        public UtilityMeter Meter(string name, UtilityType type, Guid location, UtilityMeter? parent, bool included, double usage, bool marked = false)
        {
            var meter = new UtilityMeter(Guid.NewGuid(), name, type, Device, name.ToLowerInvariant(), type == UtilityType.Water ? "m3" : "kWh",
                MeasurementKind.DeltaUsage, location, parent?.Id, included, null, From, marked);
            db.UtilityMeters.Add(meter);
            if (usage != 0)
            {
                db.TelemetrySamples.Add(Sample(Device, meter.SourceProperty, 10, usage));
            }

            return meter;
        }

        public TariffPlan Plan(
            string expression,
            (string Name, UtilityMeter? Meter)[] measured,
            (string Name, double Value)[]? constants = null,
            UtilityType type = UtilityType.Electricity)
        {
            var plan = new TariffPlan(Guid.NewGuid(), "Plan", type, "EUR", null, null, 1, TariffMode.AdvancedFormula, From);
            plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, expression, "0"));
            foreach (var (name, meter) in measured)
            {
                plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, name, TariffVariableKind.MeasuredUsage, "kWh", null,
                    meter is null ? null : $$"""{"meterId":"{{meter.Id}}"}"""));
            }

            foreach (var (name, value) in constants ?? [])
            {
                plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, name, TariffVariableKind.Constant, null, value, null));
            }

            db.TariffPlans.Add(plan);
            return plan;
        }

        public static UtilityAggregationRequest Widget(TariffPlan plan, string groupBy, IReadOnlyCollection<string>? types = null, IReadOnlyCollection<Guid>? meterIds = null) =>
            new(types ?? ["Electricity"], meterIds, null, null, plan.Id, From, To, "", groupBy, false);

        public UtilityPreviewService Preview()
        {
            var consumption = new ConsumptionCalculationService(db, TimeProvider.System);
            return new UtilityPreviewService(db, Evaluator(consumption), consumption, new FormulaEngine(), new CounterUseAgreementTests.PermissiveFilter(db));
        }

        public UtilityAggregationService Aggregation()
        {
            var consumption = new ConsumptionCalculationService(db, TimeProvider.System);
            return new UtilityAggregationService(db, consumption, Evaluator(consumption), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);
        }

        private static TariffEvaluationService Evaluator(ConsumptionCalculationService consumption) =>
            new(consumption, new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System, NullLogger<TariffEvaluationService>.Instance);
    }
}
