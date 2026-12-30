using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;
using Xunit;

namespace Reeve.Infrastructure.Tests.Utility;

public class HourlyReadPlanTests
{
    private const MeasurementKind Counter = MeasurementKind.CumulativeCounter;
    private const MeasurementKind Delta = MeasurementKind.DeltaUsage;
    private const MeasurementKind Power = MeasurementKind.InstantaneousPower;

    private static readonly DateTimeOffset From = T("10:30");
    private static readonly DateTimeOffset To = T("14:30");

    [Theory]
    [InlineData(Delta, "10:00", "13:00")]
    [InlineData(Power, "10:00", "14:00")]
    [InlineData(Counter, "11:00", "13:00")]
    public void Buckets_HistoryWithNoRawReadings_TakeTheHoursAtTheUnalignedEdgesTheKindNeeds(MeasurementKind kind, string first, string last)
    {
        HourlyReadPlan.Buckets(kind, From, To, firstRawFromHourStart: null, rawReadings: 0)
            .Should().Be((T(first), T(last)));
    }

    [Theory]
    [InlineData(Delta)]
    [InlineData(Power)]
    [InlineData(Counter)]
    public void Buckets_HistoryWithNoRawReadings_AlignedRange_TakesExactlyTheHoursInside(MeasurementKind kind)
    {
        HourlyReadPlan.Buckets(kind, T("10:00"), T("14:00"), firstRawFromHourStart: null, rawReadings: 0)
            .Should().Be((T("10:00"), T("13:00")));
    }

    [Theory]
    [InlineData(Delta, "10:00")]
    [InlineData(Power, "10:00")]
    [InlineData(Counter, "11:00")]
    public void Buckets_RawStartingInsideTheRange_EndWithTheLastHourBeforeTheFirstRawReading(MeasurementKind kind, string first)
    {
        HourlyReadPlan.Buckets(kind, From, To, firstRawFromHourStart: T("12:20"), rawReadings: 500)
            .Should().Be((T(first), T("11:00")));
    }

    [Theory]
    [InlineData(Delta, "10:15")]
    [InlineData(Power, "10:15")]
    [InlineData(Counter, "10:15")]
    [InlineData(Delta, "10:40")]
    [InlineData(Power, "10:40")]
    [InlineData(Counter, "10:40")]
    public void Buckets_RawReadingsInTheFirstHour_ReadTheRangeRaw(MeasurementKind kind, string firstRaw)
    {
        HourlyReadPlan.Buckets(kind, From, To, T(firstRaw), rawReadings: HourlyReadPlan.MaxRawSamplesPerMeter)
            .Should().BeNull();
    }

    [Theory]
    [InlineData(Delta)]
    [InlineData(Power)]
    [InlineData(Counter)]
    public void Buckets_MoreRawReadingsThanTheBudget_TakeEveryWholeHourAndLeaveTheEdgesRaw(MeasurementKind kind)
    {
        HourlyReadPlan.Buckets(kind, From, To, T("10:40"), rawReadings: HourlyReadPlan.MaxRawSamplesPerMeter + 1)
            .Should().Be((T("11:00"), T("13:00")));
    }

    [Theory]
    [InlineData(Power, true)]
    [InlineData(Delta, false)]
    [InlineData(Counter, false)]
    public void Buckets_RangeInsideOneHourWithNoRawReadings_OnlyPowerTakesThatHour(MeasurementKind kind, bool takesHour)
    {
        var buckets = HourlyReadPlan.Buckets(kind, T("10:10"), T("10:50"), firstRawFromHourStart: null, rawReadings: 0);

        if (takesHour) buckets.Should().Be((T("10:00"), T("10:00")));
        else buckets.Should().BeNull();
    }

    [Theory]
    [InlineData("14:30", "13:00")]
    [InlineData("14:50", "13:00")]
    [InlineData("15:00", "14:00")]
    public void Buckets_PowerWithARawReadingAfterTheRangeInItsLastHour_LeaveThatHourToTheRawReadings(string firstRaw, string last)
    {
        HourlyReadPlan.Buckets(Power, From, To, T(firstRaw), rawReadings: 0)
            .Should().Be((T("10:00"), T(last)));
    }

    [Theory]
    [InlineData(null, "14:30")]
    [InlineData("15:00", "14:30")]
    [InlineData("14:30", "14:30")]
    [InlineData("10:15", "10:30")]
    [InlineData("11:45", "11:45")]
    public void FirstRaw_IsTheFirstRawReadingInTheRangeOrItsEnd(string? probed, string expected)
    {
        HourlyReadPlan.FirstRaw(From, To, probed is null ? null : T(probed)).Should().Be(T(expected));
    }

    [Theory]
    [InlineData(Counter, "10:30", "11:29", false)]
    [InlineData(Counter, "10:30", "12:00", true)]
    [InlineData(Delta, "10:10", "10:50", false)]
    [InlineData(Delta, "10:50", "11:00", true)]
    [InlineData(Power, "10:10", "10:50", true)]
    public void MayUseHours_OnlyWhenTheRangeCanHoldAnHourTheKindReads(MeasurementKind kind, string from, string to, bool expected)
    {
        HourlyReadPlan.MayUseHours(kind, T(from), T(to)).Should().Be(expected);
    }

    [Theory]
    [InlineData("10:00", "10:00")]
    [InlineData("10:30", "10:00")]
    public void HourStart_IsTheWholeUtcHourAtOrBefore(string at, string expected)
    {
        HourlyReadPlan.HourStart(T(at)).Should().Be(T(expected));
    }

    private static DateTimeOffset T(string time) =>
        new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).Add(TimeSpan.Parse(time));
}
