using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class StateFreshnessGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 14, 23, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    [Theory]
    [InlineData(-600, 365 * 24 * 3600, true)]
    [InlineData(0, 365 * 24 * 3600, false)]
    [InlineData(-600, -600, true)]
    [InlineData(0, -30, false)]
    [InlineData(-60, 60, false)]
    public void A_source_time_counts_no_later_than_its_capture_plus_the_window(
        int capturedOffsetSeconds, int sourceOffsetSeconds, bool expectedStale)
    {
        var snapshot = new DeviceStateSnapshot(
            Guid.NewGuid(), "ext", "{}", Now.AddSeconds(capturedOffsetSeconds), Now.AddSeconds(sourceOffsetSeconds));

        StateFreshnessGate.IsStale(snapshot, new TestClock(Now), StaleTtl, Window, out _).Should().Be(expectedStale);
    }
}
