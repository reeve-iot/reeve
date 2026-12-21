using AwesomeAssertions;
using Reeve.Infrastructure.Household;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HouseholdGangKeyTests
{
    [Theory]
    [InlineData("outlet.channels[1].isOn", true, "outlet.channels", 1)]
    [InlineData("outlet.channels[01].isOn", false, "", 0)]
    [InlineData("outlet.channels[+1].isOn", false, "", 0)]
    [InlineData("outlet.channels[ 1].isOn", false, "", 0)]
    [InlineData("outlet.channels[1].isOff", false, "", 0)]
    [InlineData("outlet.channels[1].brightness", false, "", 0)]
    [InlineData("appliance.channels[1].targetTemperature", false, "", 0)]
    public void Classifies_only_canonical_gang_keys(string key, bool expected, string expectedRoot, int expectedIndex)
    {
        var result = HouseholdService.TryClassifyGangKey(key, out var root, out var index);
        result.Should().Be(expected);
        (root, index).Should().Be((expectedRoot, expectedIndex));
    }

    [Fact]
    public void Overlong_stored_root_falls_through()
    {
        var path = new string('a', 92);
        HouseholdService.TryClassifyGangKey($"{path}.channels[1].isOn", out var root, out var index)
            .Should().BeFalse();
        (root, index).Should().Be((string.Empty, 0));
    }

    [Fact]
    public void Maximum_length_stored_root_is_accepted()
    {
        var path = new string('a', 91);
        HouseholdService.TryClassifyGangKey($"{path}.channels[1].isOn", out var root, out var index)
            .Should().BeTrue();
        (root, index).Should().Be(($"{path}.channels", 1));
    }
}
