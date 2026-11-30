using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class ColorSpacesTests
{
    [Fact]
    public void A_fully_saturated_hue_is_its_pure_sRGB_primary()
    {
        ColorSpaces.HsToRgb(0, 100).Should().Be(((byte)255, (byte)0, (byte)0));
        ColorSpaces.HsToRgb(120, 100).Should().Be(((byte)0, (byte)255, (byte)0));
        ColorSpaces.HsToRgb(240, 100).Should().Be(((byte)0, (byte)0, (byte)255));
    }

    [Fact]
    public void A_half_saturated_hue_is_a_pale_colour_matching_the_other_two_implementations()
    {
        ColorSpaces.HsToRgb(180, 50).Should().Be(((byte)128, (byte)255, (byte)255));
    }

    [Fact]
    public void Zero_saturation_is_white_at_every_hue()
    {
        ColorSpaces.HsToRgb(0, 0).Should().Be(((byte)255, (byte)255, (byte)255));
        ColorSpaces.HsToRgb(210, 0).Should().Be(((byte)255, (byte)255, (byte)255));
    }

    [Fact]
    public void A_hue_of_360_wraps_back_onto_zero()
    {
        ColorSpaces.HsToRgb(360, 100).Should().Be(ColorSpaces.HsToRgb(0, 100));
    }

    [Fact]
    public void Out_of_range_saturation_is_clamped_rather_than_producing_nonsense_channels()
    {
        ColorSpaces.HsToRgb(0, 400).Should().Be(ColorSpaces.HsToRgb(0, 100));
        ColorSpaces.HsToRgb(0, -50).Should().Be(ColorSpaces.HsToRgb(0, 0));
    }

    [Fact]
    public void Rgb_recovers_the_hue_and_saturation_of_a_pure_primary()
    {
        ColorSpaces.RgbToHs(255, 0, 0).Should().Be((0d, 100d));
        ColorSpaces.RgbToHs(0, 255, 0).Should().Be((120d, 100d));
    }

    [Fact]
    public void A_neutral_reports_zero_saturation_so_seeding_from_white_is_stable()
    {
        ColorSpaces.RgbToHs(255, 255, 255).Should().Be((0d, 0d));
    }

    [Fact]
    public void The_pale_cyan_round_trips()
    {
        var (r, g, b) = ColorSpaces.HsToRgb(180, 50);
        ColorSpaces.RgbToHs(r, g, b).Should().Be((180d, 50d));
    }
}
