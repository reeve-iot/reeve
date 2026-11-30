using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class VesselFillTests
{
    [Fact]
    public void Baseline_below_the_fill_line_is_inside_the_amber_so_the_numeral_is_LiveInk()
    {
        var ink = VesselFill.Resolve(fill: 0.8, baseline: 0.3);

        ink.BaselineInsideFill.Should().BeTrue();
        ink.Numeral.Should().Be(VesselInkToken.LiveInk);
        ink.Hint.Should().Be(VesselInkToken.Txt);
    }

    [Fact]
    public void Baseline_above_the_fill_line_is_outside_the_amber_so_the_numeral_is_Txt()
    {
        var ink = VesselFill.Resolve(fill: 0.3, baseline: 0.8);

        ink.BaselineInsideFill.Should().BeFalse();
        ink.Numeral.Should().Be(VesselInkToken.Txt);
        ink.Hint.Should().Be(VesselInkToken.LiveInk);
    }

    [Fact]
    public void Baseline_exactly_at_the_fill_line_is_inclusive_and_counts_as_inside()
    {
        var ink = VesselFill.Resolve(fill: 0.5, baseline: 0.5);

        ink.BaselineInsideFill.Should().BeTrue("the boundary is inclusive: baseline <= fill ⇒ inside");
        ink.Numeral.Should().Be(VesselInkToken.LiveInk);
        ink.Hint.Should().Be(VesselInkToken.Txt);
    }

    [Fact]
    public void Numeral_and_hint_are_always_inverses()
    {
        foreach (var fill in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
        {
            foreach (var baseline in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
            {
                var ink = VesselFill.Resolve(fill, baseline);
                ink.Numeral.Should().NotBe(ink.Hint, $"fill={fill}, baseline={baseline} must straddle the line");
            }
        }
    }

    [Fact]
    public void Fill_above_one_is_clamped_so_a_full_vessel_makes_every_baseline_inside()
    {
        var clamped = VesselFill.Resolve(fill: 1.5, baseline: 1.0);
        var full = VesselFill.Resolve(fill: 1.0, baseline: 1.0);

        clamped.Should().Be(full);
        clamped.BaselineInsideFill.Should().BeTrue();
        clamped.Numeral.Should().Be(VesselInkToken.LiveInk);
    }

    [Fact]
    public void Negative_fill_is_clamped_to_empty_so_only_a_baseline_at_the_bottom_is_inside()
    {
        var clamped = VesselFill.Resolve(fill: -0.2, baseline: 0.1);
        var empty = VesselFill.Resolve(fill: 0.0, baseline: 0.1);

        clamped.Should().Be(empty);
        clamped.BaselineInsideFill.Should().BeFalse("an empty vessel leaves a baseline above the bottom outside");
        clamped.Numeral.Should().Be(VesselInkToken.Txt);
    }

    [Fact]
    public void Baseline_outside_the_unit_range_is_clamped_before_the_comparison()
    {
        VesselFill.Resolve(fill: 0.5, baseline: 1.5).Should()
            .Be(VesselFill.Resolve(fill: 0.5, baseline: 1.0), "baseline=1.5 clamps to the vessel top");
        VesselFill.Resolve(fill: 0.5, baseline: -0.3).Should()
            .Be(VesselFill.Resolve(fill: 0.5, baseline: 0.0), "baseline=-0.3 clamps to the vessel bottom");
    }
}

public sealed class VesselPanTests
{
    private const double Height = 296;

    [Fact]
    public void Dragging_up_raises_the_level_by_the_distance_travelled()
    {
        VesselFill.FractionForPan(startFill: 0.3, totalY: -Height / 2, height: Height)
            .Should().BeApproximately(0.8, 1e-9);
    }

    [Fact]
    public void Dragging_down_lowers_the_level_by_the_distance_travelled()
    {
        VesselFill.FractionForPan(startFill: 0.8, totalY: Height / 2, height: Height)
            .Should().BeApproximately(0.3, 1e-9);
    }

    [Fact]
    public void A_pan_that_has_not_moved_leaves_the_level_exactly_where_it_started()
    {
        VesselFill.FractionForPan(startFill: 0.42, totalY: 0, height: Height)
            .Should().Be(0.42);
    }

    [Fact]
    public void Dragging_past_the_top_clamps_at_full_rather_than_overshooting()
    {
        VesselFill.FractionForPan(startFill: 0.9, totalY: -Height, height: Height).Should().Be(1.0);
    }

    [Fact]
    public void Dragging_past_the_bottom_clamps_at_empty_rather_than_going_negative()
    {
        VesselFill.FractionForPan(startFill: 0.1, totalY: Height, height: Height).Should().Be(0.0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public void A_vessel_with_no_measured_height_yields_the_starting_level_instead_of_dividing_by_zero(double height)
    {
        VesselFill.FractionForPan(startFill: 0.55, totalY: -100, height: height).Should().Be(0.55);
    }

    [Fact]
    public void The_starting_level_is_clamped_too_so_a_bad_seed_cannot_escape_the_range()
    {
        VesselFill.FractionForPan(startFill: 1.4, totalY: 0, height: Height).Should().Be(1.0);
        VesselFill.FractionForPan(startFill: -0.2, totalY: 0, height: Height).Should().Be(0.0);
    }

    [Fact]
    public void A_drag_is_measured_from_the_pan_start_so_a_long_drag_does_not_drift()
    {
        var once = VesselFill.FractionForPan(0.2, -Height / 4, Height);
        var again = VesselFill.FractionForPan(0.2, -Height / 4, Height);
        once.Should().Be(again);
        once.Should().BeApproximately(0.45, 1e-9);
    }
}
