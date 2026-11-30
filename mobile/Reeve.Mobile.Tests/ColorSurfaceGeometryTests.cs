using AwesomeAssertions;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class ColorSurfaceGeometryTests
{
    private const double W = 300;
    private const double H = 200;

    [Fact]
    public void Hue_runs_left_to_right_across_the_surface()
    {
        ColorSurfaceGeometry.HueSaturationAt(0, 0, W, H).Hue.Should().Be(0);
        ColorSurfaceGeometry.HueSaturationAt(W / 2, 0, W, H).Hue.Should().BeApproximately(180, 1e-9);
        ColorSurfaceGeometry.HueSaturationAt(W, 0, W, H).Hue.Should().Be(360);
    }

    [Fact]
    public void Saturation_is_full_at_the_top_and_zero_at_the_bottom()
    {
        ColorSurfaceGeometry.HueSaturationAt(0, 0, W, H).Saturation.Should().Be(100);
        ColorSurfaceGeometry.HueSaturationAt(0, H, W, H).Saturation.Should().Be(0);
        ColorSurfaceGeometry.HueSaturationAt(0, H / 2, W, H).Saturation.Should().BeApproximately(50, 1e-9);
    }

    [Fact]
    public void A_touch_dragged_off_the_edge_clamps_instead_of_wrapping()
    {
        var past = ColorSurfaceGeometry.HueSaturationAt(W + 500, -80, W, H);
        past.Hue.Should().Be(360);
        past.Saturation.Should().Be(100);

        var before = ColorSurfaceGeometry.HueSaturationAt(-40, H + 90, W, H);
        before.Hue.Should().Be(0);
        before.Saturation.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(-5, 100)]
    [InlineData(300, 0)]
    public void An_unmeasured_surface_yields_a_safe_colour_instead_of_dividing_by_zero(double width, double height)
    {
        var hs = ColorSurfaceGeometry.HueSaturationAt(10, 10, width, height);
        hs.Hue.Should().Be(0);
        hs.Saturation.Should().Be(0);
    }

    [Fact]
    public void The_indicator_sits_where_the_colour_was_picked()
    {
        var pos = ColorSurfaceGeometry.PositionFor(hue: 180, saturation: 50, W, H);

        pos.X.Should().BeApproximately(W / 2, 1e-9);
        pos.Y.Should().BeApproximately(H / 2, 1e-9);
    }

    [Fact]
    public void Picking_and_placing_are_inverses()
    {
        var hs = ColorSurfaceGeometry.HueSaturationAt(210, 60, W, H);
        var pos = ColorSurfaceGeometry.PositionFor(hs.Hue, hs.Saturation, W, H);

        pos.X.Should().BeApproximately(210, 1e-9);
        pos.Y.Should().BeApproximately(60, 1e-9);
    }

    [Fact]
    public void The_indicator_stays_inside_the_surface_for_out_of_range_input()
    {
        var high = ColorSurfaceGeometry.PositionFor(hue: 900, saturation: 400, W, H);
        high.X.Should().BeInRange(0, W);
        high.Y.Should().BeInRange(0, H);

        var low = ColorSurfaceGeometry.PositionFor(hue: -90, saturation: -20, W, H);
        low.X.Should().BeInRange(0, W);
        low.Y.Should().BeInRange(0, H);
    }

    [Fact]
    public void An_unmeasured_surface_puts_the_indicator_at_the_origin()
    {
        ColorSurfaceGeometry.PositionFor(180, 50, 0, 0).Should().Be((0d, 0d));
    }
}
