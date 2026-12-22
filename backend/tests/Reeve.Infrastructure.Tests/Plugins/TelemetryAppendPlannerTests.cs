using System.Globalization;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TelemetryAppendPlannerTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly TelemetrySeriesKey Delta = new(Guid.NewGuid(), "delta");
    private static readonly TelemetrySeriesKey Power = new(Delta.DeviceSourceId, "power");
    private static readonly IReadOnlySet<(Guid, string)> DeltaIsSummed = new HashSet<(Guid, string)> { (DeviceId, Delta.MetricName) };

    private readonly TelemetryLastValues lastValues = new();
    private readonly List<PlannedTelemetryRow> stored = [];

    [Fact]
    public void A_single_plan_stores_every_repeated_reported_delta()
    {
        Ingest(Enumerable.Range(0, 3).Select(i => Reading(Delta, 5, At.AddTicks(i))).ToArray());

        Stored(Delta).Should().Equal([5d, 5d, 5d]);
    }

    [Fact]
    public void A_single_plan_stores_every_open_closed_transition()
    {
        Ingest(new[] { 1d, 0d, 1d, 0d }.Select((value, i) => Reading(Power, value, At.AddTicks(i))).ToArray());

        Stored(Power).Should().Equal([1d, 0d, 1d, 0d]);
    }

    [Fact]
    public void A_series_returning_to_an_earlier_value_stores_every_reading()
    {
        foreach (var (value, second) in new[] { (5d, 0), (6d, 1), (5d, 2) })
        {
            Ingest(Reading(Power, value, At.AddSeconds(second)));
        }

        Stored(Power).Should().Equal([5d, 6d, 5d]);
    }

    [Fact]
    public void Equal_repeats_are_one_row_across_batches_and_within_one()
    {
        Ingest(Reading(Power, 5, At));
        Ingest(Reading(Power, 5, At.AddDays(3)), Reading(Power, 5, At.AddDays(4)));

        Stored(Power).Should().Equal([5d]);
    }

    [Fact]
    public void Equal_reported_repeats_of_a_summed_series_are_all_stored()
    {
        foreach (var second in Enumerable.Range(0, 3))
        {
            Ingest(Reading(Delta, 5, At.AddSeconds(second)));
        }

        Stored(Delta).Should().Equal([5d, 5d, 5d]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_summed_value_re_sent_without_being_reported_is_not_stored_again(bool timed)
    {
        Ingest(Reading(Delta, 5, At, timed ? At : null));
        foreach (var minute in Enumerable.Range(1, 3))
        {
            var now = At.AddMinutes(minute);
            Ingest(Reading(Delta, 5, now, timed ? now : null, reported: false));
        }

        Stored(Delta).Should().Equal([5d], "a heartbeat or merged state re-sending a cached delta is not consumption");
    }

    [Fact]
    public void A_plan_that_was_not_committed_does_not_move_the_last_stored_value()
    {
        Ingest(Reading(Power, 5, At));

        Plan(Reading(Power, 6, At.AddSeconds(10))).Rows.Should().ContainSingle();
        Ingest(Reading(Power, 5, At.AddSeconds(20)));

        Stored(Power).Should().Equal([5d], "the 6 was never stored, so a later 5 repeats the stored value");
    }

    [Fact]
    public void An_equal_reading_observed_before_the_latest_stored_one_is_appended_without_becoming_the_latest()
    {
        Ingest(Reading(Power, 5, At, observedAt: At.AddSeconds(10)));
        Ingest(Reading(Power, 5, At, observedAt: At.AddSeconds(5)));
        Ingest(Reading(Power, 5, At, observedAt: At.AddSeconds(11)));

        stored.Select(row => row.Sample.RecordedAtUtc).Should().Equal([At.AddSeconds(10), At.AddSeconds(5)],
            "a late reading is back-filled, and the series' latest stays the later one");
    }

    [Fact]
    public void Another_replica_reading_the_same_timed_report_derives_the_same_row()
    {
        var reading = Reading(Power, 5, At, observedAt: At.AddSeconds(1));
        Ingest(reading);

        var elsewhere = TelemetryAppendPlanner.Plan(
            [reading with { CapturedAtUtc = At.AddMilliseconds(400) }], new TelemetryLastValues(), DeltaIsSummed, SourceTimeWindow);

        elsewhere.Rows.Should().ContainSingle().Which.Sample.Id.Should().Be(stored.Single().Sample.Id);
    }

    private static TimeSpan SourceTimeWindow => new TelemetryIngestOptions().SourceTimeWindow;

    private TelemetryAppendPlan Plan(params TelemetryReading[] readings) =>
        TelemetryAppendPlanner.Plan(readings, lastValues, DeltaIsSummed, SourceTimeWindow);

    private void Ingest(params TelemetryReading[] readings)
    {
        var plan = Plan(readings);
        stored.AddRange(plan.Rows);
        lastValues.Advance(plan.Advances);
    }

    private double?[] Stored(TelemetrySeriesKey series) =>
        stored.Where(row => row.Reading.Series == series).Select(row => row.Sample.NumericValue).ToArray();

    private static TelemetryReading Reading(
        TelemetrySeriesKey series, double value, DateTimeOffset capturedAt, DateTimeOffset? observedAt = null, bool reported = true) =>
        new(series, DeviceId, TelemetryValueKind.Number, value.ToString("R", CultureInfo.InvariantCulture), value, null, null, null,
            capturedAt, observedAt, reported);
}
