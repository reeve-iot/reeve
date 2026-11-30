using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkFreshnessUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 14, 23, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan DefaultLabelTtl = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    [Fact]
    public void State_push_with_no_source_timestamp_is_fresh()
        => InfrastructureDeviceEventSink
            .ComputeStatePushFreshness(DeviceAvailability.Online, Now, sourceObservedAtUtc: null, DefaultLabelTtl, Window)
            .Should().Be("fresh", "a heartbeat re-publish was just ingested at `now`, so we heard from the device now");

    [Fact]
    public void State_push_with_recent_source_timestamp_is_fresh()
        => InfrastructureDeviceEventSink
            .ComputeStatePushFreshness(DeviceAvailability.Online, Now, Now.AddSeconds(-30), DefaultLabelTtl, Window)
            .Should().Be("fresh");

    [Fact]
    public void State_push_with_old_source_timestamp_is_stale()
        => InfrastructureDeviceEventSink
            .ComputeStatePushFreshness(DeviceAvailability.Online, Now, Now.AddMinutes(-10), DefaultLabelTtl, Window)
            .Should().Be("stale", "the source itself reported it was last seen 10 minutes ago");

    [Fact]
    public void Offline_short_circuits_regardless_of_timestamp()
        => InfrastructureDeviceEventSink
            .ComputeStatePushFreshness(DeviceAvailability.Offline, Now, Now, DefaultLabelTtl, Window)
            .Should().Be("offline");

    [Theory]
    [InlineData(0, "fresh")]
    [InlineData(119, "fresh")]
    [InlineData(121, "stale")]
    public void ComputeFreshness_uses_the_default_label_window(int ageSeconds, string expected)
        => InfrastructureDeviceEventSink
            .ComputeFreshness(DeviceAvailability.Online, Now, Now.AddSeconds(-ageSeconds), DefaultLabelTtl)
            .Should().Be(expected);

    [Fact]
    public void ComputeFreshness_is_unknown_when_never_observed()
        => InfrastructureDeviceEventSink
            .ComputeFreshness(DeviceAvailability.Online, Now, observedAtUtc: null, DefaultLabelTtl)
            .Should().Be("unknown");

    [Fact]
    public void ComputeFreshness_honours_a_tuned_label_ttl()
    {
        var observedFiveMinutesAgo = Now.AddMinutes(-5);

        InfrastructureDeviceEventSink
            .ComputeFreshness(DeviceAvailability.Online, Now, observedFiveMinutesAgo, DefaultLabelTtl)
            .Should().Be("stale", "5 minutes exceeds the default 120s label window");

        InfrastructureDeviceEventSink
            .ComputeFreshness(DeviceAvailability.Online, Now, observedFiveMinutesAgo, TimeSpan.FromMinutes(10))
            .Should().Be("fresh", "a 10-minute label TTL makes a 5-minute-old reading fresh");
    }

    [Fact]
    public void ComputeFreshness_label_boundary_is_inclusive_at_the_configured_ttl()
    {
        var ttl = TimeSpan.FromSeconds(300);

        InfrastructureDeviceEventSink
            .ComputeFreshness(DeviceAvailability.Online, Now, Now.AddSeconds(-300), ttl)
            .Should().Be("fresh", "age exactly at the TTL is still fresh (<=)");

        InfrastructureDeviceEventSink
            .ComputeFreshness(DeviceAvailability.Online, Now, Now.AddSeconds(-301), ttl)
            .Should().Be("stale", "one second past the configured TTL flips to stale");
    }
}
