using AwesomeAssertions;
using Reeve.Application.Analytics;

namespace Reeve.Application.Tests.Analytics;

public sealed class AnalyticsSourceSelectorTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);

    private static AnalyticsSourceSelector DefaultSelector =>
        new(TimeSpan.FromDays(7));

    [Fact]
    public void ChooseSource_ExactlySevenDays_ReturnsRaw()
    {
        var selector = DefaultSelector;
        var start = Anchor;
        var end = Anchor.AddDays(7);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.Raw,
            "a window of exactly 7 days equals the threshold and must route to Raw");
    }

    [Fact]
    public void ChooseSource_SevenDaysPlusOneSecond_ReturnsHourlyAggregate()
    {
        var selector = DefaultSelector;
        var start = Anchor;
        var end = Anchor.AddDays(7).AddSeconds(1);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.HourlyAggregate,
            "a window of 7 days + 1 second exceeds the threshold and must route to HourlyAggregate");
    }

    [Fact]
    public void ChooseSource_OneDay_ReturnsRaw()
    {
        var selector = DefaultSelector;
        var start = Anchor;
        var end = Anchor.AddDays(1);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.Raw,
            "a window of 1 day is well within the 7-day threshold");
    }

    [Fact]
    public void ChooseSource_ThreeSixtyFiveDays_ReturnsHourlyAggregate()
    {
        var selector = DefaultSelector;
        var start = Anchor;
        var end = Anchor.AddDays(365);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.HourlyAggregate,
            "a window of 365 days far exceeds the 7-day threshold");
    }

    [Fact]
    public void ChooseSource_WithFourteenDayThreshold_EightDaysReturnsRaw()
    {
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(14));
        var start = Anchor;
        var end = Anchor.AddDays(8);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.Raw,
            "8 days is within the 14-day custom threshold");
    }

    [Fact]
    public void ChooseSource_WithFourteenDayThreshold_ExactlyFourteenDaysReturnsRaw()
    {
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(14));
        var start = Anchor;
        var end = Anchor.AddDays(14);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.Raw,
            "exactly 14 days equals the 14-day custom threshold boundary and must be Raw");
    }

    [Fact]
    public void ChooseSource_WithFourteenDayThreshold_FourteenDaysPlusOneSecondReturnsHourlyAggregate()
    {
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(14));
        var start = Anchor;
        var end = Anchor.AddDays(14).AddSeconds(1);

        var result = selector.ChooseSource(start, end);

        result.Should().Be(AnalyticsSource.HourlyAggregate,
            "14 days + 1 second crosses the 14-day custom threshold");
    }

    [Fact]
    public void ChooseSource_EqualInstants_ReturnsRaw()
    {
        var selector = DefaultSelector;
        var instant = Anchor;

        var result = selector.ChooseSource(instant, instant);

        result.Should().Be(AnalyticsSource.Raw,
            "a zero-width window has width = 0 which is <= the threshold");
    }

    [Fact]
    public void ChooseSource_RangeEndBeforeRangeStart_ThrowsArgumentException()
    {
        var selector = DefaultSelector;
        var start = Anchor;
        var end = Anchor.AddHours(-1);

        var act = () => selector.ChooseSource(start, end);

        act.Should().Throw<ArgumentException>(
            "end before start is an invalid range and must throw");
    }

    [Fact]
    public void Constructor_ZeroThreshold_ThrowsArgumentOutOfRangeException()
    {
        var act = () => new AnalyticsSourceSelector(TimeSpan.Zero);

        act.Should().Throw<ArgumentOutOfRangeException>(
            "threshold must be positive");
    }

    [Fact]
    public void Constructor_NegativeThreshold_ThrowsArgumentOutOfRangeException()
    {
        var act = () => new AnalyticsSourceSelector(TimeSpan.FromDays(-1));

        act.Should().Throw<ArgumentOutOfRangeException>(
            "threshold must be positive");
    }
}
