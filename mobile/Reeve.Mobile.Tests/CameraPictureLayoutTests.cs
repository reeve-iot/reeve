using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CameraPictureLayoutTests
{
    [Theory]
    [InlineData(380, 915)]
    [InlineData(883, 412)]
    [InlineData(1900, 1000)]
    public void The_picture_never_exceeds_sixteen_to_nine_of_the_width_or_the_visible_height(double width, double visible)
    {
        var picture = CameraPictureLayout.PictureHeight(width, visible, fullScreen: false);

        picture.Should().BeLessThanOrEqualTo(width * 9 / 16);
        picture.Should().BeLessThan(visible);
    }

    [Theory]
    [InlineData(380, 915)]
    [InlineData(883, 363)]
    [InlineData(500, 308)]
    public void The_picture_is_the_largest_that_fits_so_it_touches_one_of_the_bounds(double width, double visible)
    {
        var picture = CameraPictureLayout.PictureHeight(width, visible, fullScreen: false);

        var touches = picture == width * 9 / 16 || picture == visible - CameraPictureLayout.Breathing;
        touches.Should().BeTrue();
    }

    [Fact]
    public void Upright_the_width_is_the_limit_and_a_taller_window_changes_nothing()
    {
        CameraPictureLayout.PictureHeight(380, 915, false).Should().Be(CameraPictureLayout.PictureHeight(380, 1200, false));
    }

    [Fact]
    public void On_its_side_the_height_is_the_limit_and_a_wider_window_changes_nothing()
    {
        var picture = CameraPictureLayout.PictureHeight(883, 363, false);

        picture.Should().Be(CameraPictureLayout.PictureHeight(1400, 363, false));
        picture.Should().BeGreaterThan(CameraPictureLayout.PictureHeight(883, 300, false), "a taller window gives a larger picture");
    }

    [Fact]
    public void A_wide_short_window_gives_a_larger_picture_than_a_narrow_tall_one()
    {
        var upright = CameraPictureLayout.PictureHeight(380, 915, false);
        var sideways = CameraPictureLayout.PictureHeight(883, 363, false);

        sideways.Should().BeGreaterThan(upright, "the picture grows to the visible height once there is width to spare");
    }

    [Fact]
    public void Full_screen_takes_all_the_visible_height()
    {
        CameraPictureLayout.PictureHeight(883, 411, fullScreen: true).Should().Be(411);
    }
}
