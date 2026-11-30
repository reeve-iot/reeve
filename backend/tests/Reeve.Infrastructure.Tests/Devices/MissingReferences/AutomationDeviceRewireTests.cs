using AwesomeAssertions;
using Reeve.Infrastructure.Devices.MissingReferences;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class AutomationDeviceRewireTests
{
    private static readonly Guid MergedAway = Guid.Parse("5f97fe3e-aaaa-4bbb-8ccc-000000000001");
    private static readonly Guid Target = Guid.Parse("5f97fe3e-aaaa-4bbb-8ccc-000000000002");
    private static readonly Guid Other = Guid.Parse("5f97fe3e-aaaa-4bbb-8ccc-000000000003");

    [Theory]
    [InlineData("""{"deviceId":"{0}","canonicalCapabilityKey":"switch.isOn","toValue":"true"}""")]
    [InlineData("""{"Device":"{\"deviceId\":\"{0}\",\"key\":\"light.isOn\"}","On":true}""")]
    [InlineData("""{"Devices":["{0}","{2}"]}""")]
    public void Every_mention_of_the_merged_away_device_points_at_the_target_and_nothing_else_moves(string template)
    {
        var json = Fill(template, MergedAway.ToString("D").ToUpperInvariant());

        var rewired = AutomationDeviceRewire.Rewrite(json, MergedAway, Target);

        rewired.Should().Be(Fill(template, Target.ToString("D")));
    }

    [Fact]
    public void Json_that_does_not_mention_the_device_is_left_as_it_is()
    {
        var json = $$"""{"deviceId":"{{Other}}"}""";

        AutomationDeviceRewire.Rewrite(json, MergedAway, Target).Should().Be(json);
        AutomationDeviceRewire.Rewrite(null, MergedAway, Target).Should().BeNull();
    }

    private static string Fill(string template, string device) =>
        template.Replace("{0}", device).Replace("{2}", Other.ToString("D"));
}
