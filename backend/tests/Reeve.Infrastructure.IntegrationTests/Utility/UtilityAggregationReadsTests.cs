using System.Data.Common;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    [Fact]
    public async Task Telemetry_reads_per_meter_do_not_grow_with_the_number_of_buckets_and_the_buckets_add_up_to_the_meter_totals()
    {
        var reads = new TelemetryReadCounter();
        await using var db = TestDbContextFactory.Create(nameof(Telemetry_reads_per_meter_do_not_grow_with_the_number_of_buckets_and_the_buckets_add_up_to_the_meter_totals) + Guid.NewGuid(), interceptors: [reads]);
        var deltaDevice = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xDELTA", "Delta", "Outlet", null, DeviceAvailability.Online, Day);
        var powerDevice = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xPOWER", "Power", "Outlet", null, DeviceAvailability.Online, Day);
        var delta = new UtilityMeter(Guid.NewGuid(), "Delta", Domain.Entities.UtilityType.Electricity, deltaDevice.Id, "energy", "kWh",
            Domain.Entities.MeasurementKind.DeltaUsage, null, null, true, null, Day);
        var power = new UtilityMeter(Guid.NewGuid(), "Power", Domain.Entities.UtilityType.Electricity, powerDevice.Id, "power", "W",
            Domain.Entities.MeasurementKind.InstantaneousPower, null, null, true, null, Day);
        db.UtilityMeters.AddRange(delta, power);

        db.TelemetrySamples.AddRange(
            Sample(deltaDevice.Id, "energy", 10, 1), Sample(deltaDevice.Id, "energy", 70, 2), Sample(deltaDevice.Id, "energy", 130, 3),
            Sample(powerDevice.Id, "power", 0, 1000), Sample(powerDevice.Id, "power", 30, 1000), Sample(powerDevice.Id, "power", 60, 1000),
            Sample(powerDevice.Id, "power", 90, 1000), Sample(powerDevice.Id, "power", 120, 1000), Sample(powerDevice.Id, "power", 150, 1000));
        await db.SaveChangesAsync();

        var from = Day;
        var to = Day.AddHours(3);
        var consumption = new ConsumptionCalculationService(db);
        var aggregation = new UtilityAggregationService(db, consumption, Substitute.For<ITariffEvaluationService>(), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);

        async Task<(int Reads, UtilityAggregationResponse Result)> Request(string granularity)
        {
            var before = reads.Count;
            var response = await aggregation.GetAggregationAsync(Guid.NewGuid(),
                new UtilityAggregationRequest(["Electricity"], null, null, null, null, from, to, granularity, UtilityGroupBy.Meter, false));
            return (reads.Count - before, response);
        }

        var (readsOfOneBucket, _) = await Request(UtilityGranularity.Day);
        var (readsOfThreeBuckets, result) = await Request(UtilityGranularity.Hour);

        readsOfOneBucket.Should().Be(5,
            "each meter probes its first raw reading and reads its rows once, and the power meter also reads the first reading after the range to anchor its end");
        readsOfThreeBuckets.Should().Be(readsOfOneBucket, "each meter's telemetry is read once for the range and sliced into buckets in memory");

        var totalOf = async (UtilityMeter m) => (await consumption.CalculateAsync(m, from, to, CancellationToken.None)).NormalizedValue;
        result.Rows.Single(r => r.DisplayName == "Delta").Usage.Should().Be(await totalOf(delta)).And.Be(6);
        result.Rows.Single(r => r.DisplayName == "Power").Usage.Should().BeApproximately(await totalOf(power), 1e-12).And.BeApproximately(2.5, 1e-9);
        result.TimeSeries.Select(p => p.Usage).Should().SatisfyRespectively(
            first => first.Should().BeApproximately(1 + 1.0, 1e-9),
            second => second.Should().BeApproximately(2 + 1.0, 1e-9),
            third => third.Should().BeApproximately(3 + 0.5, 1e-9));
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
