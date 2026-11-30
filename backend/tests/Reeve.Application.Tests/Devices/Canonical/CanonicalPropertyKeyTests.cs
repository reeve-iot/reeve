using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalPropertyKeyTests
{
    [Theory]
    [InlineData("outlet.channels[0].isOn", "outlet", 0)]
    [InlineData("some_type.v2.channels[17].isOn", "some_type.v2", 17)]
    [InlineData("_x.channels[0].isOn", "_x", 0)]
    public void Parses_and_formats_canonical_channel_keys(string key, string path, int index)
    {
        CanonicalPropertyKey.TryParse(key, out var parsedPath, out var parsedIndex, out var member).Should().BeTrue();
        (parsedPath, parsedIndex, member).Should().Be((path, index, "isOn"));
        CanonicalPropertyKey.Format(parsedPath, parsedIndex, member).Should().Be(key);
    }

    [Theory]
    [InlineData("outlet.channels[1]")]
    [InlineData("outlet.channels[1].")]
    [InlineData("outlet.channels[1]xisOn")]
    [InlineData("outlet.channels[].isOn")]
    [InlineData("out-let.channels[1].isOn")]
    [InlineData("2outlet.channels[1].isOn")]
    [InlineData("outlet.channels[01].isOn")]
    [InlineData("outlet.channels[+1].isOn")]
    [InlineData("outlet.channels[ 1].isOn")]
    [InlineData("outlet.channels[-1].isOn")]
    [InlineData("outlet.channels[2147483648].isOn")]
    [InlineData("outlet.channels[1].isOff")]
    [InlineData("outlet.channels[1].brightness")]
    [InlineData("outlet.channels[1].isON")]
    [InlineData("outlet.channels[1].isOn.extra")]
    [InlineData("outlet.channels[1].isOn.channels[2].isOn")]
    [InlineData(".channels[1].isOn")]
    public void Rejects_malformed_or_unsupported_channel_keys(string key)
    {
        CanonicalPropertyKey.TryParse(key, out var path, out var index, out var member).Should().BeFalse();
        (path, index, member).Should().Be((string.Empty, 0, string.Empty));
    }

    [Fact]
    public void Rejects_null_key_and_resets_outputs()
    {
        CanonicalPropertyKey.TryParse(null!, out var path, out var index, out var member).Should().BeFalse();
        (path, index, member).Should().Be((string.Empty, 0, string.Empty));
    }
}
