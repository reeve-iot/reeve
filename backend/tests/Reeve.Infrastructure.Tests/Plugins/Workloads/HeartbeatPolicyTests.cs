using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class HeartbeatPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Default_cadence_30s_yields_90s_floor()
    {
        HeartbeatPolicy.LivenessTimeout(30).Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void Small_cadence_is_clamped_to_the_90s_floor()
    {
        HeartbeatPolicy.LivenessTimeout(10).Should().Be(TimeSpan.FromSeconds(90));
        HeartbeatPolicy.LivenessTimeout(1).Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void Large_cadence_scales_past_the_floor()
    {
        HeartbeatPolicy.LivenessTimeout(60).Should().Be(TimeSpan.FromSeconds(180));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public void Absent_or_nonpositive_cadence_falls_back_to_the_default(int? heartbeatSeconds)
    {
        HeartbeatPolicy.LivenessTimeout(heartbeatSeconds).Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void IsTimedOut_is_false_at_and_before_the_boundary_true_strictly_after()
    {
        HeartbeatPolicy.IsTimedOut(Now, Now.AddSeconds(89), 30).Should().BeFalse();
        HeartbeatPolicy.IsTimedOut(Now, Now.AddSeconds(90), 30).Should().BeFalse();
        HeartbeatPolicy.IsTimedOut(Now, Now.AddSeconds(91), 30).Should().BeTrue();
    }

    [Fact]
    public void IsTimedOut_uses_the_scaled_timeout_for_a_large_cadence()
    {
        HeartbeatPolicy.IsTimedOut(Now, Now.AddSeconds(179), 60).Should().BeFalse();
        HeartbeatPolicy.IsTimedOut(Now, Now.AddSeconds(181), 60).Should().BeTrue();
    }
}
