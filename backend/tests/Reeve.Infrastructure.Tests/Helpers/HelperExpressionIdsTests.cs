using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperExpressionIdsTests
{
    private static readonly Guid From = Guid.Parse("66666666-0000-0000-0000-00000000000a");
    private static readonly Guid To = Guid.Parse("66666666-0000-0000-0000-00000000000b");

    private static string Replaced(string body) => HelperExpressionIds.ReplaceDevice(body, From, To);

    [Fact]
    public void Every_device_reference_by_the_id_takes_the_new_one()
    {
        var from = From.ToString("N");
        var to = To.ToString("N");

        Replaced($"${{device.{from}.light.isOn}} && jsonPath(${{deviceRaw.{from.ToUpperInvariant()}}}, \"$.v\") > ${{device.{from}.sensor.temperature}}")
            .Should().Be($"${{device.{to}.light.isOn}} && jsonPath(${{deviceRaw.{to}}}, \"$.v\") > ${{device.{to}.sensor.temperature}}");
        Replaced($"${{deviceRaw.{from}[0]}}").Should().Be($"${{deviceRaw.{to}[0]}}");
        Replaced($"${{deviceRaw.{from}.v}}").Should().Be($"${{deviceRaw.{to}.v}}");
    }

    [Theory]
    [InlineData("concat(\"device.{0}.light.isOn\", \"${{device.{0}.light.isOn}}\")")]
    [InlineData("${{helper.{0}}} && ${{helper.device.{0}}}")]
    [InlineData("${{device.{0}0.light.isOn}} && ${{device.x{0}.light.isOn}} && ${{device. {0}.light.isOn}}")]
    [InlineData("${{device.Lamp.light.isOn}}")]
    public void Anything_but_a_whole_device_id_segment_of_a_reference_stays(string template)
    {
        var body = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, From.ToString("N"));

        Replaced(body).Should().Be(body);
    }
}
