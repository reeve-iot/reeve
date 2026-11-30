using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class ScheduledCoefficientResolverTests
{
    private readonly ScheduledCoefficientResolver _resolver = new();

    private static readonly Guid VariableId = Guid.NewGuid();
    private static readonly Guid PlanId = Guid.NewGuid();

    private static TariffVariable MakeVariable(double? defaultValue = null) =>
        new(VariableId, PlanId, "energy_rate", TariffVariableKind.ScheduledCoefficient, null, defaultValue, null);

    private static ScheduledCoefficientRule MakeRule(
        int priority,
        byte daysOfWeek,
        TimeOnly start,
        TimeOnly end,
        double value,
        DateOnly? validFrom = null,
        DateOnly? validTo = null)
    {
        var id = Guid.NewGuid();
        return new ScheduledCoefficientRule(id, VariableId, priority, daysOfWeek, start, end, value, validFrom, validTo);
    }

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static DateOnly DateAt(int year, int month, int day) => new(year, month, day);

    private static readonly TimeZoneInfo Warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    [Theory]
    [InlineData("2026-01-15T21:30:00Z", 0.4)]
    [InlineData("2026-01-15T20:30:00Z", 0.9)]
    [InlineData("2026-01-16T04:30:00Z", 0.4)]
    [InlineData("2026-01-16T05:30:00Z", 0.9)]
    [InlineData("2026-07-15T20:30:00Z", 0.4)]
    [InlineData("2026-07-15T19:30:00Z", 0.9)]
    [InlineData("2026-07-16T03:30:00Z", 0.4)]
    [InlineData("2026-07-16T04:30:00Z", 0.9)]
    public void Resolve_NightRule_FollowsTheHomeWallClockInWinterAndSummer(string instant, double expected)
    {
        var night = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.4);

        var result = _resolver.Resolve(MakeVariable(defaultValue: 0.9), [night], DateTimeOffset.Parse(instant), Warsaw);

        result.Value.Should().Be(expected);
    }

    [Fact]
    public void Resolve_WeekdayRule_UsesTheHomeDayNotTheUtcDay()
    {
        const byte Saturday = 1 << (int)DayOfWeek.Saturday;
        var weekend = MakeRule(0, Saturday, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.3);
        var saturdayAtHalfPastMidnightInWarsaw = new DateTimeOffset(2026, 1, 16, 23, 30, 0, TimeSpan.Zero);

        _resolver.Resolve(MakeVariable(defaultValue: 0.9), [weekend], saturdayAtHalfPastMidnightInWarsaw, Warsaw)
            .Value.Should().Be(0.3);
        _resolver.Resolve(MakeVariable(defaultValue: 0.9), [weekend], saturdayAtHalfPastMidnightInWarsaw, TimeZoneInfo.Utc)
            .Value.Should().Be(0.9);
    }

    [Fact]
    public void SplitIntoBuckets_AcrossTheSpringChange_PutsEveryBoundaryOnTheHomeWallClock()
    {
        var from = new DateTimeOffset(2026, 3, 28, 23, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 30, 22, 0, 0, TimeSpan.Zero);
        var night = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.4);

        var boundaries = _resolver.SplitIntoBuckets(from, to, [night], Warsaw, CancellationToken.None);

        boundaries.Should().Equal(
            from,
            new DateTimeOffset(2026, 3, 29, 4, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 29, 20, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 29, 22, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 30, 4, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 30, 20, 0, 0, TimeSpan.Zero),
            to);
    }

    [Theory]
    [InlineData("2026-10-25T00:30:00Z")]
    [InlineData("2026-10-25T01:30:00Z")]
    public void Resolve_RuleInTheRepeatedAutumnHour_MatchesBothOccurrences(string instant)
    {
        var repeatedHour = MakeRule(0, 0, new TimeOnly(2, 0), new TimeOnly(3, 0), 0.4);

        _resolver.Resolve(MakeVariable(defaultValue: 0.9), [repeatedHour], DateTimeOffset.Parse(instant), Warsaw)
            .Value.Should().Be(0.4);
    }

    [Fact]
    public void SplitIntoBuckets_AcrossTheAutumnChange_SpansBothOccurrencesOfTheRepeatedHour()
    {
        var from = new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 10, 25, 23, 0, 0, TimeSpan.Zero);
        var repeatedHour = MakeRule(0, 0, new TimeOnly(2, 0), new TimeOnly(3, 0), 0.4);

        var boundaries = _resolver.SplitIntoBuckets(from, to, [repeatedHour], Warsaw, CancellationToken.None);

        boundaries.Should().Equal(
            from,
            new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero),
            to);
    }

    [Fact]
    public void SplitIntoBuckets_PutsABoundaryAtEveryHomeMidnight()
    {
        var from = new DateTimeOffset(2026, 1, 16, 12, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 18, 12, 0, 0, TimeSpan.Zero);
        var weekdayNight = MakeRule(0, 0b0111110, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.4);

        var boundaries = _resolver.SplitIntoBuckets(from, to, [weekdayNight], Warsaw, CancellationToken.None);

        boundaries.Should().Contain(new DateTimeOffset(2026, 1, 16, 23, 0, 0, TimeSpan.Zero))
            .And.Contain(new DateTimeOffset(2026, 1, 17, 23, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Resolve_SingleDayRule_MatchesWithinRange()
    {
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 1, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.92);
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_SingleDayRule_NoMatchOutsideRange_UsesDefault()
    {
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);
        var variable = MakeVariable(defaultValue: 0.55);

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 1, 23), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.55);
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_NoMatchAndNoDefault_Throws()
    {
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);
        var variable = MakeVariable();

        var act = () => _resolver.Resolve(variable, [rule], At(2024, 1, 1, 23), TimeZoneInfo.Utc);

        act.Should().Throw<MissingScheduledCoefficientValueException>()
            .WithMessage("*energy_rate*");
    }

    [Fact]
    public void Resolve_MidnightCrossingRule_MatchesBefore06()
    {
        var rule = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.55);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 1, 3), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.55);
    }

    [Fact]
    public void Resolve_MidnightCrossingRule_MatchesAfter22()
    {
        var rule = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.55);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 1, 23), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.55);
    }

    [Fact]
    public void Resolve_MidnightCrossingRule_NoMatchMidDay()
    {
        var rule = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.55);
        var variable = MakeVariable(defaultValue: 0.92);

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 1, 10), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.92);
    }

    [Fact]
    public void Resolve_WeekdayRule_MatchesOnWeekday()
    {
        var rule = MakeRule(0, 62, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.92);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 1, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.92);
    }

    [Fact]
    public void Resolve_WeekdayRule_NoMatchOnWeekend()
    {
        var rule = MakeRule(0, 62, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.92);
        var variable = MakeVariable(defaultValue: 0.55);

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 6, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.55);
    }

    [Fact]
    public void Resolve_WeekendRule_MatchesOnWeekend()
    {
        var rule = MakeRule(0, 65, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.40);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 7, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.40);
    }

    [Fact]
    public void Resolve_NullDaysOfWeek_MatchesAllDays()
    {
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 1, 6, 10), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.92);
    }

    [Fact]
    public void Resolve_HigherPriorityRuleWins()
    {
        var defaultRule = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.92);
        var specialRule = MakeRule(1, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.40);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [defaultRule, specialRule], At(2024, 1, 1, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.40);
    }

    [Fact]
    public void Resolve_LowerPriorityRuleIgnoredWhenHigherMatches()
    {
        var defaultRule = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.92);
        var highRule = MakeRule(2, 62, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.85);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [defaultRule, highRule], At(2024, 1, 1, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.85);
    }

    [Fact]
    public void Resolve_SamePriorityOverlap_ReturnsFirstAndAddsWarning()
    {
        var ruleA = MakeRule(1, 0, new TimeOnly(0, 0), new TimeOnly(12, 0), 0.70);
        var ruleB = MakeRule(1, 0, new TimeOnly(0, 0), new TimeOnly(12, 0), 0.80);
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [ruleA, ruleB], At(2024, 1, 1, 6), TimeZoneInfo.Utc);

        result.Warnings.Should().ContainSingle()
            .Which.Should().Contain("priority 1");
    }

    [Fact]
    public void Resolve_RuleNotYetValid_NotMatched()
    {
        var futureRule = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.55,
            validFrom: DateAt(2025, 1, 1));
        var variable = MakeVariable(defaultValue: 0.92);

        var result = _resolver.Resolve(variable, [futureRule], At(2024, 6, 15, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.92);
    }

    [Fact]
    public void Resolve_RuleExpired_NotMatched()
    {
        var expiredRule = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.55,
            validTo: DateAt(2023, 12, 31));
        var variable = MakeVariable(defaultValue: 0.92);

        var result = _resolver.Resolve(variable, [expiredRule], At(2024, 6, 15, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.92);
    }

    [Fact]
    public void Resolve_RuleWithinValidRange_IsMatched()
    {
        var rule = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.55,
            validFrom: DateAt(2024, 1, 1),
            validTo: DateAt(2024, 12, 31));
        var variable = MakeVariable();

        var result = _resolver.Resolve(variable, [rule], At(2024, 6, 15, 12), TimeZoneInfo.Utc);

        result.Value.Should().Be(0.55);
    }

    [Fact]
    public void Resolve_StartEqualsEnd_MatchesAllHours()
    {
        var rule = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.99);
        var variable = MakeVariable();

        _resolver.Resolve(variable, [rule], At(2024, 1, 1, 0), TimeZoneInfo.Utc).Value.Should().Be(0.99);
        _resolver.Resolve(variable, [rule], At(2024, 1, 1, 11), TimeZoneInfo.Utc).Value.Should().Be(0.99);
        _resolver.Resolve(variable, [rule], At(2024, 1, 1, 23), TimeZoneInfo.Utc).Value.Should().Be(0.99);
    }

    [Fact]
    public void SplitIntoBuckets_NoRules_ReturnsBothBoundaries()
    {
        var from = At(2024, 1, 1, 0);
        var to = At(2024, 1, 1, 23, 59);

        var buckets = _resolver.SplitIntoBuckets(from, to, [], TimeZoneInfo.Utc, CancellationToken.None);

        buckets.Should().Equal(from, to);
    }

    [Fact]
    public void SplitIntoBuckets_SingleRule_InsertsChangePoints()
    {
        var from = At(2024, 1, 1, 0);
        var to = At(2024, 1, 2, 0);
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);

        var buckets = _resolver.SplitIntoBuckets(from, to, [rule], TimeZoneInfo.Utc, CancellationToken.None);

        var expectedBoundaries = new[]
        {
            At(2024, 1, 1, 0),
            At(2024, 1, 1, 6),
            At(2024, 1, 1, 22),
            At(2024, 1, 2, 0)
        };
        buckets.Should().Equal(expectedBoundaries);
    }

    [Fact]
    public void SplitIntoBuckets_MultiDayRange_InsertsChangePointsEachDay()
    {
        var from = At(2024, 1, 1, 0);
        var to = At(2024, 1, 3, 0);
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);

        var buckets = _resolver.SplitIntoBuckets(from, to, [rule], TimeZoneInfo.Utc, CancellationToken.None);

        buckets.Should().Contain(At(2024, 1, 1, 6));
        buckets.Should().Contain(At(2024, 1, 1, 22));
        buckets.Should().Contain(At(2024, 1, 2, 6));
        buckets.Should().Contain(At(2024, 1, 2, 22));
        buckets.First().Should().Be(from);
        buckets.Last().Should().Be(to);
    }

    [Fact]
    public void SplitIntoBuckets_MidnightCrossingRule_InsertsChangePoints()
    {
        var from = At(2024, 1, 1, 0);
        var to = At(2024, 1, 2, 0);
        var rule = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.55);

        var buckets = _resolver.SplitIntoBuckets(from, to, [rule], TimeZoneInfo.Utc, CancellationToken.None);

        buckets.Should().Contain(At(2024, 1, 1, 6));
        buckets.Should().Contain(At(2024, 1, 1, 22));
    }

    [Fact]
    public void SplitIntoBuckets_Cancelled_StopsInsteadOfWalkingTheRange()
    {
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var split = () => _resolver.SplitIntoBuckets(At(2024, 1, 1, 0), At(2029, 1, 1, 0), [rule], TimeZoneInfo.Utc, cancelled.Token);

        split.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void SplitIntoBuckets_FromEqualsTo_ReturnsSinglePoint()
    {
        var from = At(2024, 1, 1, 12);
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);

        var buckets = _resolver.SplitIntoBuckets(from, from, [rule], TimeZoneInfo.Utc, CancellationToken.None);

        buckets.Should().ContainSingle().Which.Should().Be(from);
    }

    [Fact]
    public void SplitIntoBuckets_BoundaryOutsideRange_NotIncluded()
    {
        var from = At(2024, 1, 1, 10);
        var to = At(2024, 1, 1, 20);
        var rule = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);

        var buckets = _resolver.SplitIntoBuckets(from, to, [rule], TimeZoneInfo.Utc, CancellationToken.None);

        buckets.Should().Equal(from, to);
    }

    [Fact]
    public void SplitIntoBuckets_MultipleRules_AllChangePointsIncluded()
    {
        var from = At(2024, 1, 1, 0);
        var to = At(2024, 1, 2, 0);
        var rule1 = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(13, 0), 0.92);
        var rule2 = MakeRule(0, 0, new TimeOnly(15, 0), new TimeOnly(22, 0), 0.92);

        var buckets = _resolver.SplitIntoBuckets(from, to, [rule1, rule2], TimeZoneInfo.Utc, CancellationToken.None);

        buckets.Should().Contain(At(2024, 1, 1, 6));
        buckets.Should().Contain(At(2024, 1, 1, 13));
        buckets.Should().Contain(At(2024, 1, 1, 15));
        buckets.Should().Contain(At(2024, 1, 1, 22));
        buckets.Should().BeInAscendingOrder();
    }

    [Fact]
    public void Resolve_TimeOfUseTariff_ThreeRanges_CorrectCoefficients()
    {
        var offPeak = MakeRule(0, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 0.55);
        var onPeak = MakeRule(0, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 0.92);
        var variable = MakeVariable();

        _resolver.Resolve(variable, [offPeak, onPeak], At(2024, 1, 1, 3), TimeZoneInfo.Utc).Value.Should().Be(0.55);
        _resolver.Resolve(variable, [offPeak, onPeak], At(2024, 1, 1, 12), TimeZoneInfo.Utc).Value.Should().Be(0.92);
        _resolver.Resolve(variable, [offPeak, onPeak], At(2024, 1, 1, 23), TimeZoneInfo.Utc).Value.Should().Be(0.55);
    }

    [Fact]
    public void Resolve_WeekdayPeakWeekendFlat_CorrectPriorityResolution()
    {
        var flat = MakeRule(0, 0, new TimeOnly(0, 0), new TimeOnly(0, 0), 0.60);
        var weekdayPeak = MakeRule(1, 62, new TimeOnly(8, 0), new TimeOnly(20, 0), 0.95);
        var variable = MakeVariable();

        _resolver.Resolve(variable, [flat, weekdayPeak], At(2024, 1, 1, 10), TimeZoneInfo.Utc).Value.Should().Be(0.95);
        _resolver.Resolve(variable, [flat, weekdayPeak], At(2024, 1, 1, 22), TimeZoneInfo.Utc).Value.Should().Be(0.60);
        _resolver.Resolve(variable, [flat, weekdayPeak], At(2024, 1, 6, 10), TimeZoneInfo.Utc).Value.Should().Be(0.60);
    }
}
