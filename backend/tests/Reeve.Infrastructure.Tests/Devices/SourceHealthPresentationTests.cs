using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class SourceHealthPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(120);

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    [InlineData(120)]
    public void Online_source_heard_within_the_window_stays_Online(int ageSeconds)
        => SourceHealthPresentation
            .Compute(SourceHealth.Online, Now.AddSeconds(-ageSeconds), Now, Ttl)
            .Should().Be(SourceHealth.Online);

    [Theory]
    [InlineData(121)]
    [InlineData(7200)]
    public void Online_source_silent_past_the_window_decays_to_Degraded(int ageSeconds)
        => SourceHealthPresentation
            .Compute(SourceHealth.Online, Now.AddSeconds(-ageSeconds), Now, Ttl)
            .Should().Be(SourceHealth.Degraded);

    [Fact]
    public void Explicit_Offline_is_never_masked_by_recency()
        => SourceHealthPresentation
            .Compute(SourceHealth.Offline, Now, Now, Ttl)
            .Should().Be(SourceHealth.Offline);

    [Fact]
    public void Explicit_Degraded_passes_through_unchanged()
        => SourceHealthPresentation
            .Compute(SourceHealth.Degraded, Now.AddHours(-2), Now, Ttl)
            .Should().Be(SourceHealth.Degraded);

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void Non_positive_ttl_disables_the_decay(int ttlSeconds)
        => SourceHealthPresentation
            .Compute(SourceHealth.Online, Now.AddHours(-5), Now, TimeSpan.FromSeconds(ttlSeconds))
            .Should().Be(SourceHealth.Online);

    [Theory]
    [InlineData(60)]
    [InlineData(7200)]
    public void Source_badge_agrees_with_the_device_freshness_label_for_the_same_instant(int ageSeconds)
    {
        var lastHeard = Now.AddSeconds(-ageSeconds);
        var freshness = DeviceFreshnessLabel.Compute(DeviceAvailability.Online, lastHeard, Now, Ttl);
        var health = SourceHealthPresentation.Compute(SourceHealth.Online, lastHeard, Now, Ttl);

        if (freshness == "stale")
        {
            health.Should().Be(SourceHealth.Degraded, "a stale device must not present a confident Online source");
        }
        else
        {
            health.Should().Be(SourceHealth.Online, "a fresh device keeps its Online source");
        }
    }
}
