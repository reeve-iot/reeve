using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceFreshnessLabelTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 14, 23, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan DefaultLabelTtl = TimeSpan.FromSeconds(120);

    [Theory]
    [InlineData(0, "fresh")]
    [InlineData(119, "fresh")]
    [InlineData(121, "stale")]
    public void The_label_uses_the_default_label_window(int ageSeconds, string expected)
        => DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, Now.AddSeconds(-ageSeconds), Now, DefaultLabelTtl)
            .Should().Be(expected);

    [Fact]
    public void The_label_is_unknown_when_never_observed()
        => DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, observedAtUtc: null, Now, DefaultLabelTtl)
            .Should().Be("unknown");

    [Fact]
    public void The_label_honours_a_tuned_label_ttl()
    {
        var observedFiveMinutesAgo = Now.AddMinutes(-5);

        DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, observedFiveMinutesAgo, Now, DefaultLabelTtl)
            .Should().Be("stale", "5 minutes exceeds the default 120s label window");

        DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, observedFiveMinutesAgo, Now, TimeSpan.FromMinutes(10))
            .Should().Be("fresh", "a 10-minute label TTL makes a 5-minute-old reading fresh");
    }

    [Fact]
    public void The_label_boundary_is_inclusive_at_the_configured_ttl()
    {
        var ttl = TimeSpan.FromSeconds(300);

        DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, Now.AddSeconds(-300), Now, ttl)
            .Should().Be("fresh", "age exactly at the TTL is still fresh (<=)");

        DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, Now.AddSeconds(-301), Now, ttl)
            .Should().Be("stale", "one second past the configured TTL flips to stale");
    }
}
