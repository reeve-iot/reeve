using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed partial class UtilityAggregationReadsTests
{
    private static readonly DateTimeOffset Day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(24, 0)]
    [InlineData(2.5, 1)]
    public async Task Telemetry_reads_do_not_grow_with_the_number_of_buckets_and_the_buckets_add_up_to_the_meter_totals(double nowHour, int expectedReads)
    {
        var reads = new TelemetryReadCounter();
        await using var db = TestDbContextFactory.Create(nameof(Telemetry_reads_do_not_grow_with_the_number_of_buckets_and_the_buckets_add_up_to_the_meter_totals) + Guid.NewGuid(), interceptors: [reads]);
        var deltaDevice = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xDELTA", "Delta", "Outlet", null, DeviceAvailability.Online, Day);
        var powerDevice = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xPOWER", "Power", "Outlet", null, DeviceAvailability.Online, Day);
        LogicalDeviceTestBuilder.AddDeviceState(db, powerDevice, JsonDocument.Parse("{}"), Day, Day);
        var delta = new UtilityMeter(Guid.NewGuid(), "Delta", Domain.Entities.UtilityType.Electricity, deltaDevice.Id, "energy", "kWh",
            Domain.Entities.MeasurementKind.DeltaUsage, null, null, true, null, Day);
        var power = new UtilityMeter(Guid.NewGuid(), "Power", Domain.Entities.UtilityType.Electricity, powerDevice.Id, "power", "W",
            Domain.Entities.MeasurementKind.InstantaneousPower, null, null, true, null, Day);
        db.UtilityMeters.AddRange(delta, power);

        db.TelemetrySamples.AddRange(
            Sample(deltaDevice.Id, "energy", 10, 1), Sample(deltaDevice.Id, "energy", 70, 2), Sample(deltaDevice.Id, "energy", 130, 3),
            Sample(powerDevice.Id, "power", 0, 1000), Sample(powerDevice.Id, "power", 150, 0));
        var clock = new FakeTimeProvider(Day.AddHours(nowHour));
        await StoredHours.FillAsync(db, clock);

        var from = Day;
        var to = Day.AddHours(3);
        var aggregation = new UtilityAggregationService(db, StoredHours.Reader(db, clock), Substitute.For<ITariffEvaluationService>(), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);

        async Task<(int Reads, UtilityAggregationResponse Result)> Request(string granularity)
        {
            var before = reads.Count;
            var response = await aggregation.GetAggregationAsync(Guid.NewGuid(),
                new UtilityAggregationRequest(["Electricity"], null, null, null, null, from, to, granularity, UtilityGroupBy.Meter, false));
            return (reads.Count - before, response);
        }

        var (readsOfOneBucket, _) = await Request(UtilityGranularity.Day);
        var (readsOfThreeBuckets, result) = await Request(UtilityGranularity.Hour);

        readsOfOneBucket.Should().Be(expectedReads, "stored hours need no telemetry and the live part is read once for all meters");
        readsOfThreeBuckets.Should().Be(readsOfOneBucket, "the range is read once and sliced into buckets in memory");

        var totalOf = async (UtilityMeter m) => (await StoredHours.UseAsync(db, clock, m, from, to)).NormalizedValue;
        result.Rows.Single(r => r.DisplayName == "Delta").Usage.Should().Be(await totalOf(delta)).And.Be(6);
        result.Rows.Single(r => r.DisplayName == "Power").Usage.Should().BeApproximately(await totalOf(power), 1e-12).And.BeApproximately(2.5, 1e-9);
        result.TimeSeries.Select(p => p.Usage).Should().SatisfyRespectively(
            first => first.Should().BeApproximately(1 + 1.0, 1e-9),
            second => second.Should().BeApproximately(2 + 1.0, 1e-9),
            third => third.Should().BeApproximately(3 + 0.5, 1e-9));
    }

    [Fact]
    public async Task A_historical_preview_reads_a_meter_once_however_many_components_the_tariff_has()
    {
        var reads = new TelemetryReadCounter();
        await using var db = TestDbContextFactory.Create(nameof(A_historical_preview_reads_a_meter_once_however_many_components_the_tariff_has) + Guid.NewGuid(), interceptors: [reads]);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xPOWER", "Power", "Outlet", null, DeviceAvailability.Online, Day);
        LogicalDeviceTestBuilder.AddDeviceState(db, device, JsonDocument.Parse("{}"), Day, Day);
        var meter = new UtilityMeter(Guid.NewGuid(), "Power", Domain.Entities.UtilityType.Electricity, device.Id, "power", "W",
            Domain.Entities.MeasurementKind.InstantaneousPower, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        db.TelemetrySamples.AddRange(Sample(device.Id, "power", 0, 1000), Sample(device.Id, "power", 150, 0));
        var plan = new TariffPlan(Guid.NewGuid(), "Rates", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.AdvancedFormula, Day);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate + usage * day_rate", "0"));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", Domain.Entities.TariffVariableKind.MeasuredUsage, "kWh", null, null));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", Domain.Entities.TariffVariableKind.Constant, "PLN/kWh", 2, null));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "day_rate", Domain.Entities.TariffVariableKind.ScheduledCoefficient, "PLN/kWh", 1, null));
        db.TariffPlans.Add(plan);
        var clock = new FakeTimeProvider(Day.AddHours(2.5));
        await StoredHours.FillAsync(db, clock);
        var tariff = new TariffEvaluationService(new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, clock, NullLogger<TariffEvaluationService>.Instance);
        var preview = new UtilityPreviewService(db, tariff, StoredHours.Reader(db, clock), new FormulaEngine(), new CounterUseAgreementTests.PermissiveFilter(db));
        var beforeCalculation = reads.Count;
        await StoredHours.UseAsync(db, clock, meter, Day, Day.AddHours(3));
        var readsOfOneCalculation = reads.Count - beforeCalculation;
        var beforePreview = reads.Count;

        var result = await preview.HistoricalPreviewAsync(Guid.NewGuid(),
            new HistoricalSensorPreviewRequest(meter.Id, null, null, false, Day, Day.AddHours(3), plan.Id));

        (reads.Count - beforePreview).Should().Be(readsOfOneCalculation).And.Be(1);
        result.TotalUsage.Should().BeApproximately(2.5, 1e-9);
        result.EstimatedCost.Should().BeApproximately(7.5, 1e-9);
    }

    private static TelemetrySample Sample(Guid deviceId, string metric, int minute, double value) =>
        new(Guid.NewGuid(), deviceId, Day.AddMinutes(minute), metric, value, null, null, null, "normal");

    private sealed partial class TelemetryReadCounter : DbCommandInterceptor
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (ReadsRawTelemetry(command)) Interlocked.Increment(ref count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static bool ReadsRawTelemetry(DbCommand command) =>
            RawTable.IsMatch(command.CommandText.Replace("\"", string.Empty, StringComparison.Ordinal)) && command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);

        [GeneratedRegex(@"\btelemetry\.device_telemetry\b", RegexOptions.CultureInvariant)]
        private static partial Regex RawTable { get; }
    }
}
