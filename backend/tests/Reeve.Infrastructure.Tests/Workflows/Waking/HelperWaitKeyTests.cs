using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Waking;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Waking;

public sealed class HelperWaitKeyTests
{
    private static readonly Guid Helper = Guid.Parse("6F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");

    [Fact]
    public void A_helper_key_reads_back_its_helper_and_is_no_property_key()
    {
        var key = HelperWaitKey.Of(Helper);

        HelperWaitKey.TryParse(key, out var helperId).Should().BeTrue();
        helperId.Should().Be(Helper);
        PropertyWaitKey.TryParse(key, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("helper/")]
    [InlineData("6f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f")]
    [InlineData("6f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f/light.brightness")]
    [InlineData("helper/6f1c2d3e4a5b4c6d8e9f0a1b2c3d4e5f")]
    public void A_key_that_is_not_a_helper_key_does_not_parse(string key) =>
        HelperWaitKey.TryParse(key, out _).Should().BeFalse();
}
