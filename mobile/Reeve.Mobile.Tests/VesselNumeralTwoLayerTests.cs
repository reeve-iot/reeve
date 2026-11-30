using System.Runtime.CompilerServices;
using System.Xml.Linq;
using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class VesselNumeralTwoLayerTests
{
    private static readonly XNamespace Maui = "http://schemas.microsoft.com/dotnet/2021/maui";

    [Fact]
    public void SubmergedBand_covers_the_amber_bottom_fraction_in_the_top_left_axis()
    {
        VesselFill.SubmergedBand(0.0, 296).Should().Be((296.0, 0.0));

        VesselFill.SubmergedBand(1.0, 296).Should().Be((0.0, 296.0));

        VesselFill.SubmergedBand(0.5, 296).Should().Be((148.0, 148.0));
    }

    [Fact]
    public void SubmergedBand_clamps_fill_and_never_returns_a_negative_height()
    {
        VesselFill.SubmergedBand(1.5, 296).Should().Be(VesselFill.SubmergedBand(1.0, 296));
        VesselFill.SubmergedBand(-0.3, 296).Should().Be(VesselFill.SubmergedBand(0.0, 296));

        var (_, height) = VesselFill.SubmergedBand(-0.3, 296);
        height.Should().BeGreaterThanOrEqualTo(0);
    }
}
