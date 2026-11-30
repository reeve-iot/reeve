using System.Globalization;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TelemetrySampleIdentityTests
{
    private static readonly DateTimeOffset Captured = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Source = new("7b1c0a52-3d7e-4f55-9a53-0f3a3d2b8e11");

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    [Theory]
    [InlineData(-120.0)]
    [InlineData(-90.0)]
    [InlineData(0.0)]
    [InlineData(5.0)]
    [InlineData(120.0)]
    public void A_source_time_within_the_window_around_capture_is_the_recorded_time(double offsetSeconds)
    {
        var source = Captured.AddSeconds(offsetSeconds);

        var recorded = TelemetrySampleIdentity.RecordedAt(source, Captured, lastRecordedAtUtc: null, Window);

        recorded.Should().Be(new TelemetryRecordedTime(source, FromSource: true));
    }

    [Theory]
    [InlineData(-120.001)]
    [InlineData(120.001)]
    [InlineData(-3 * 3600.0)]
    [InlineData(5 * 3600.0)]
    [InlineData(-400 * 24 * 3600.0)]
    public void A_source_time_outside_the_window_falls_back_to_capture_time(double offsetSeconds)
    {
        var recorded = TelemetrySampleIdentity.RecordedAt(Captured.AddSeconds(offsetSeconds), Captured, lastRecordedAtUtc: null, Window);

        recorded.Should().Be(new TelemetryRecordedTime(Captured, FromSource: false));
    }

    [Fact]
    public void The_window_is_the_configured_one()
    {
        var source = Captured.AddMinutes(-10);

        TelemetrySampleIdentity.RecordedAt(source, Captured, null, TimeSpan.FromMinutes(15)).At.Should().Be(source);
        TelemetrySampleIdentity.RecordedAt(source, Captured, null, TimeSpan.FromMinutes(5)).At.Should().Be(Captured);
    }

    [Fact]
    public void A_source_time_further_behind_the_series_than_the_window_falls_back_to_capture_time()
    {
        var last = Captured.AddSeconds(90);
        var source = Captured.AddSeconds(-40);

        TelemetrySampleIdentity.RecordedAt(source, Captured, last, Window)
            .Should().Be(new TelemetryRecordedTime(Captured, FromSource: false));
    }

    [Fact]
    public void A_source_time_behind_the_series_by_no_more_than_the_window_is_kept_as_a_reorder()
    {
        var last = Captured.AddSeconds(60);
        var source = Captured.AddSeconds(-60);

        TelemetrySampleIdentity.RecordedAt(source, Captured, last, Window)
            .Should().Be(new TelemetryRecordedTime(source, FromSource: true));
    }

    [Theory]
    [InlineData(120.001)]
    [InlineData(5 * 3600.0)]
    [InlineData(400 * 24 * 3600.0)]
    public void A_state_source_time_ahead_of_the_host_by_more_than_the_window_orders_at_the_end_of_the_window(double offsetSeconds)
    {
        TelemetrySampleIdentity.StateOrderingInstant(Captured.AddSeconds(offsetSeconds), Captured, Window)
            .Should().Be(Captured + Window);
    }

    [Theory]
    [InlineData(-120.001)]
    [InlineData(-3 * 3600.0)]
    [InlineData(-27 * 365 * 24 * 3600.0)]
    public void A_state_source_time_behind_the_host_by_more_than_the_window_orders_at_capture_time(double offsetSeconds)
    {
        TelemetrySampleIdentity.StateOrderingInstant(Captured.AddSeconds(offsetSeconds), Captured, Window)
            .Should().Be(Captured);
    }

    [Theory]
    [InlineData(120.0)]
    [InlineData(5.0)]
    [InlineData(-120.0)]
    public void A_state_source_time_within_the_window_orders_as_reported(double offsetSeconds)
    {
        var source = Captured.AddSeconds(offsetSeconds);

        TelemetrySampleIdentity.StateOrderingInstant(source, Captured, Window).Should().Be(source);
    }

    [Theory]
    [InlineData(120.001, 120.0)]
    [InlineData(400 * 24 * 3600.0, 120.0)]
    [InlineData(60.0, 60.0)]
    [InlineData(-3 * 3600.0, -3 * 3600.0)]
    public void A_source_time_used_for_freshness_is_held_at_the_end_of_the_window_and_never_moved_forward(double offsetSeconds, double expectedOffsetSeconds)
    {
        TelemetrySampleIdentity.NotAheadOfCapture(Captured.AddSeconds(offsetSeconds), Captured, Window)
            .Should().Be(Captured.AddSeconds(expectedOffsetSeconds));
    }

    [Fact]
    public void A_state_without_a_source_time_has_no_ordering_instant()
    {
        TelemetrySampleIdentity.StateOrderingInstant(null, Captured, Window).Should().BeNull();
    }

    [Fact]
    public void No_source_time_records_capture_time()
    {
        TelemetrySampleIdentity.RecordedAt(null, Captured, null, Window)
            .Should().Be(new TelemetryRecordedTime(Captured, FromSource: false));
    }

    [Fact]
    public void A_source_time_in_another_offset_is_compared_and_recorded_as_the_same_instant()
    {
        var sameInstantElsewhere = Captured.ToOffset(TimeSpan.FromHours(2)).AddSeconds(-30);

        var recorded = TelemetrySampleIdentity.RecordedAt(sameInstantElsewhere, Captured, null, Window).At;

        recorded.Should().Be(Captured.AddSeconds(-30));
        TelemetrySampleIdentity.ForNumber(Source, "m", recorded, 1)
            .Should().Be(TelemetrySampleIdentity.ForNumber(Source, "m", Captured.AddSeconds(-30), 1));
    }

    [Fact]
    public void Instants_the_column_cannot_tell_apart_record_the_same_time_and_id()
    {
        var a = TelemetrySampleIdentity.RecordedAt(Captured.AddTicks(3), Captured.AddSeconds(1), null, Window).At;
        var b = TelemetrySampleIdentity.RecordedAt(Captured.AddTicks(7), Captured.AddSeconds(2), null, Window).At;

        a.Should().Be(b);
        TelemetrySampleIdentity.ForNumber(Source, "m", a, 1).Should().Be(TelemetrySampleIdentity.ForNumber(Source, "m", b, 1));
    }

    [Fact]
    public void The_same_reading_gets_the_same_id_under_any_current_culture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var invariant = TelemetrySampleIdentity.ForNumber(Source, "sensor.temperature", Captured, 1234.5678);
            var invariantSmall = TelemetrySampleIdentity.ForNumber(Source, "sensor.temperature", Captured, -0.000012345);

            CultureInfo.CurrentCulture = new CultureInfo("pl-PL");
            TelemetrySampleIdentity.ForNumber(Source, "sensor.temperature", Captured, 1234.5678).Should().Be(invariant);
            TelemetrySampleIdentity.ForNumber(Source, "sensor.temperature", Captured, -0.000012345).Should().Be(invariantSmall);

            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            TelemetrySampleIdentity.ForNumber(Source, "sensor.temperature", Captured, 1234.5678).Should().Be(invariant);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Two_spellings_of_one_number_are_one_reading()
    {
        TelemetrySampleIdentity.ForNumber(Source, "power", Captured, double.Parse("21.50", CultureInfo.InvariantCulture))
            .Should().Be(TelemetrySampleIdentity.ForNumber(Source, "power", Captured, double.Parse("2.15e1", CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Every_part_of_a_reading_distinguishes_its_id()
    {
        var baseline = TelemetrySampleIdentity.ForNumber(Source, "power", Captured, 10);

        new[]
        {
            baseline,
            TelemetrySampleIdentity.ForNumber(Guid.NewGuid(), "power", Captured, 10),
            TelemetrySampleIdentity.ForNumber(Source, "energy", Captured, 10),
            TelemetrySampleIdentity.ForNumber(Source, "power", Captured.AddTicks(TimeSpan.TicksPerMicrosecond), 10),
            TelemetrySampleIdentity.ForNumber(Source, "power", Captured, 10.000000001),
            TelemetrySampleIdentity.ForText(Source, "power", Captured, "10"),
        }.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_text_value_never_shares_an_id_with_the_bool_it_spells()
    {
        TelemetrySampleIdentity.ForText(Source, "state", Captured, "true")
            .Should().NotBe(TelemetrySampleIdentity.ForBool(Source, "state", Captured, true));
        TelemetrySampleIdentity.ForBool(Source, "state", Captured, true)
            .Should().NotBe(TelemetrySampleIdentity.ForBool(Source, "state", Captured, false));
    }

    [Fact]
    public void Moving_characters_between_metric_name_and_value_changes_the_id()
    {
        TelemetrySampleIdentity.ForText(Source, "ab", Captured, "c")
            .Should().NotBe(TelemetrySampleIdentity.ForText(Source, "a", Captured, "bc"));
    }

    [Fact]
    public void A_derived_id_never_lands_in_the_random_id_space_of_rows_written_before_it()
    {
        TelemetrySampleIdentity.ForNumber(Source, "power", Captured, 10).Version
            .Should().NotBe(Guid.NewGuid().Version);
    }
}
