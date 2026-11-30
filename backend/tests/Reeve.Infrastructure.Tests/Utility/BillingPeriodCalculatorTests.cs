using AwesomeAssertions;
using Reeve.Infrastructure.Utility;
using Xunit;

namespace Reeve.Infrastructure.Tests.Utility;

public class BillingPeriodCalculatorTests
{
    [Theory]
    [InlineData(1, "2024-05-15T12:00:00Z", "2024-05-01T00:00:00Z", "2024-06-01T00:00:00Z")]
    [InlineData(12, "2024-05-15T12:00:00Z", "2024-05-12T00:00:00Z", "2024-06-12T00:00:00Z")]
    [InlineData(12, "2024-05-10T12:00:00Z", "2024-04-12T00:00:00Z", "2024-05-12T00:00:00Z")]
    [InlineData(31, "2024-02-15T12:00:00Z", "2024-01-31T00:00:00Z", "2024-02-29T00:00:00Z")]
    [InlineData(31, "2023-02-15T12:00:00Z", "2023-01-31T00:00:00Z", "2023-02-28T00:00:00Z")]
    public void GetCurrentBillingPeriod_ReturnsCorrectRange(int startDay, string nowStr, string expectedFromStr, string expectedToStr)
    {
        var now = DateTimeOffset.Parse(nowStr);
        var expectedFrom = DateTimeOffset.Parse(expectedFromStr);
        var expectedTo = DateTimeOffset.Parse(expectedToStr);

        var (from, to) = BillingPeriodCalculator.GetCurrentBillingPeriod(startDay, now, TimeZoneInfo.Utc);

        from.Should().Be(expectedFrom);
        to.Should().Be(expectedTo);
    }

    [Theory]
    [InlineData(1, "2024-05-15T12:00:00Z", "2024-04-01T00:00:00Z", "2024-05-01T00:00:00Z")]
    [InlineData(12, "2024-05-15T12:00:00Z", "2024-04-12T00:00:00Z", "2024-05-12T00:00:00Z")]
    [InlineData(31, "2024-03-15T12:00:00Z", "2024-01-31T00:00:00Z", "2024-02-29T00:00:00Z")]
    public void GetPreviousBillingPeriod_ReturnsCorrectRange(int startDay, string nowStr, string expectedFromStr, string expectedToStr)
    {
        var now = DateTimeOffset.Parse(nowStr);
        var expectedFrom = DateTimeOffset.Parse(expectedFromStr);
        var expectedTo = DateTimeOffset.Parse(expectedToStr);

        var (from, to) = BillingPeriodCalculator.GetPreviousBillingPeriod(startDay, now, TimeZoneInfo.Utc);

        from.Should().Be(expectedFrom);
        to.Should().Be(expectedTo);
    }

    [Theory]
    [InlineData("2026-05-15T12:00:00Z", "2026-04-30T22:00:00Z", "2026-05-31T22:00:00Z")]
    [InlineData("2026-04-30T22:30:00Z", "2026-04-30T22:00:00Z", "2026-05-31T22:00:00Z")]
    [InlineData("2026-04-30T21:30:00Z", "2026-03-31T22:00:00Z", "2026-04-30T22:00:00Z")]
    [InlineData("2026-01-15T12:00:00Z", "2025-12-31T23:00:00Z", "2026-01-31T23:00:00Z")]
    [InlineData("2026-03-15T12:00:00Z", "2026-02-28T23:00:00Z", "2026-03-31T22:00:00Z")]
    public void GetCurrentBillingPeriod_StartsAtMidnightOfTheHomeZone(string nowStr, string expectedFromStr, string expectedToStr)
    {
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

        var (from, to) = BillingPeriodCalculator.GetCurrentBillingPeriod(1, DateTimeOffset.Parse(nowStr), warsaw);

        from.Should().Be(DateTimeOffset.Parse(expectedFromStr));
        to.Should().Be(DateTimeOffset.Parse(expectedToStr));
    }
}
