using AwesomeAssertions;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class DialGeometryTests
{
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(40, 0, false)]
    [InlineData(100, 0, true)]
    [InlineData(0, -100, true)]
    [InlineData(-71, 71, true)]
    [InlineData(170, 0, false)]
    public void Only_a_touch_near_the_arc_takes_the_dial(double x, double y, bool taken)
    {
        DialGeometry.IsOnRing(x, y, size: 248).Should().Be(taken);
    }

    private const double Min = 10d;
    private const double Max = 30d;

    [Fact]
    public void The_track_starts_at_the_lower_left_and_sweeps_270_degrees()
    {
        DialGeometry.AngleFor(Min, Min, Max).Should().Be(135d);
        DialGeometry.AngleFor(Max, Min, Max).Should().Be(405d);
        DialGeometry.AngleFor(20d, Min, Max).Should().Be(270d, "the midpoint sits straight up");
    }

    [Theory]
    [InlineData(135d, 10d)]
    [InlineData(270d, 20d)]
    [InlineData(405d, 30d)]
    [InlineData(45d, 30d)]
    public void An_angle_on_the_track_selects_its_value(double angle, double expected)
        => DialGeometry.ValueFor(angle, Min, Max).Should().Be(expected);

    [Theory]
    [InlineData(100d, 10d)]
    [InlineData(134d, 10d)]
    [InlineData(46d, 30d)]
    [InlineData(80d, 30d)]
    public void A_touch_in_the_bottom_gap_resolves_to_the_nearer_end(double angle, double expected)
        => DialGeometry.ValueFor(angle, Min, Max).Should().Be(expected);

    [Fact]
    public void A_negative_angle_is_normalised_rather_than_wrapping_wildly()
    {
        DialGeometry.ValueFor(-90d, Min, Max).Should().Be(20d, "-90° is straight up, i.e. the midpoint");
        DialGeometry.ValueFor(-135d, Min, Max).Should().Be(16.5d);
    }

    [Fact]
    public void Values_snap_to_half_a_degree()
    {
        DialGeometry.Snap(20.24d, Min, Max).Should().Be(20d);
        DialGeometry.Snap(20.26d, Min, Max).Should().Be(20.5d);
        DialGeometry.Snap(20.74d, Min, Max).Should().Be(20.5d);
    }

    [Fact]
    public void The_step_grid_is_anchored_at_the_domain_minimum_not_at_zero()
    {
        DialGeometry.Snap(15.2d, 15.2d, 30d).Should().Be(15.2d);
        DialGeometry.Snap(15.3d, 15.2d, 30d).Should().Be(15.2d);
        DialGeometry.Snap(15.5d, 15.2d, 30d).Should().Be(15.7d);
    }

    [Fact]
    public void A_value_never_leaves_its_domain()
    {
        DialGeometry.Snap(-40d, Min, Max).Should().Be(Min);
        DialGeometry.Snap(900d, Min, Max).Should().Be(Max);
    }

    [Fact]
    public void A_degenerate_domain_is_survivable()
    {
        DialGeometry.Fraction(20d, 20d, 20d).Should().Be(0d);
        DialGeometry.ValueFor(270d, 20d, 20d).Should().Be(20d);
    }

    [Fact]
    public void Angle_and_value_round_trip_across_the_whole_track()
    {
        for (var value = Min; value <= Max; value += 0.5d)
        {
            var angle = DialGeometry.AngleFor(value, Min, Max);
            DialGeometry.ValueFor(angle, Min, Max).Should().BeApproximately(value, 1e-9,
                $"turning the dial to {value} and reading it back must give {value}");
        }
    }

    [Fact]
    public void The_fill_fraction_matches_the_handle_angle()
    {
        var value = 22.5d;
        var fraction = DialGeometry.Fraction(value, Min, Max);

        fraction.Should().Be(0.625d);
        DialGeometry.AngleFor(value, Min, Max).Should().Be(135d + (270d * 0.625d));
    }
}
