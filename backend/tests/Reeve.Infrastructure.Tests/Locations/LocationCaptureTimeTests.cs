using AwesomeAssertions;
using Reeve.Infrastructure.Locations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Locations;

public sealed class LocationCaptureTimeTests
{
    private static readonly DateTimeOffset ServerNow = DateTimeOffset.Parse("2026-11-20T18:00:00Z");

    [Theory]
    [InlineData(10)]
    [InlineData(0)]
    [InlineData(-10)]
    public void A_backlog_flushed_newest_first_keeps_its_capture_order_whatever_the_phone_clock(int phoneClockAheadMinutes)
    {
        var phoneAhead = TimeSpan.FromMinutes(phoneClockAheadMinutes);
        DateTimeOffset Phone(DateTimeOffset serverTime) => serverTime + phoneAhead;

        var backlogCapturedAt = ServerNow.AddMinutes(-4);
        var newestCapturedAt = ServerNow;
        var nextCapturedAt = ServerNow.AddMinutes(1);

        var newest = LocationCaptureTime.Resolve(Phone(newestCapturedAt), Phone(ServerNow), ServerNow);
        var backlog = LocationCaptureTime.Resolve(
            Phone(backlogCapturedAt), Phone(ServerNow.AddSeconds(1)), ServerNow.AddSeconds(1));
        var next = LocationCaptureTime.Resolve(Phone(nextCapturedAt), Phone(nextCapturedAt), nextCapturedAt);

        backlog.Should().BeBefore(newest, "the backlog was captured before the newest fix and must stay history");
        next.Should().BeAfter(newest, "a fix captured after the newest one must drive presence again");
        newest.Should().BeCloseTo(newestCapturedAt, TimeSpan.FromSeconds(1));
        backlog.Should().BeCloseTo(backlogCapturedAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_report_without_a_send_time_keeps_the_clamp()
    {
        LocationCaptureTime.Resolve(ServerNow.AddMinutes(10), null, ServerNow).Should().Be(ServerNow);
        LocationCaptureTime.Resolve(ServerNow.AddMinutes(-3), null, ServerNow).Should().Be(ServerNow.AddMinutes(-3));
        LocationCaptureTime.Resolve(default, null, ServerNow).Should().Be(ServerNow);
    }

    [Fact]
    public void A_capture_time_after_its_own_send_time_is_taken_as_captured_at_arrival()
    {
        LocationCaptureTime.Resolve(ServerNow.AddMinutes(3), ServerNow.AddMinutes(1), ServerNow)
            .Should().Be(ServerNow);
    }

    [Fact]
    public void An_absurd_age_dates_the_fix_as_old_history_instead_of_failing_the_report()
    {
        var resolve = () => LocationCaptureTime.Resolve(
            DateTimeOffset.Parse("0001-01-02T00:00:00Z"), DateTimeOffset.Parse("9999-12-31T00:00:00Z"), ServerNow);

        resolve.Should().NotThrow().Which.Should().Be(DateTimeOffset.UnixEpoch);
    }
}
