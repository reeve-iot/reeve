using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Waking;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Waking;

public sealed class PropertyWaitKeyTests
{
    private static readonly Guid Device = Guid.Parse("6F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");

    [Theory]
    [InlineData("light.brightness")]
    [InlineData("outlet.channels[2].isOn")]
    public void A_property_key_reads_back_its_device_and_property(string property)
    {
        var parsed = PropertyWaitKey.TryParse(PropertyWaitKey.Of(Device, property), out var deviceId, out var read);

        parsed.Should().BeTrue();
        deviceId.Should().Be(Device);
        read.Should().Be(property);
    }

    [Fact]
    public void A_bare_device_or_trigger_id_is_no_property_key()
    {
        PropertyWaitKey.TryParse(PropertyWaitKey.OfDevice(Device), out _, out _).Should().BeFalse();
        PropertyWaitKey.TryParse(Guid.NewGuid().ToString("D"), out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("k")]
    [InlineData("6f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f/")]
    [InlineData("6f1c2d3e4a5b4c6d8e9f0a1b2c3d4e5f/light.brightness")]
    [InlineData(" 6f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f/light.brightness")]
    [InlineData("light.brightness/6f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f")]
    public void A_key_that_is_not_a_device_id_and_a_property_does_not_parse(string key) =>
        PropertyWaitKey.TryParse(key, out _, out _).Should().BeFalse();
}
