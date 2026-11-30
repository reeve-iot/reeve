using AwesomeAssertions;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Tests;

public sealed class ToggleMapTests
{
    [Theory]
    [InlineData("ON")]
    [InlineData("On")]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("open")]
    public void TryToBool_returns_true_for_every_documented_on_form(string vendorValue)
    {
        ToggleMap.TryToBool(vendorValue).Should().Be(true,
            because: $"'{vendorValue}' is a documented on-form");
    }

    [Theory]
    [InlineData("OFF")]
    [InlineData("Off")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("no")]
    [InlineData("close")]
    public void TryToBool_returns_false_for_every_documented_off_form(string vendorValue)
    {
        ToggleMap.TryToBool(vendorValue).Should().Be(false,
            because: $"'{vendorValue}' is a documented off-form");
    }

    [Fact]
    public void TryToBool_string_1_maps_to_true()
    {
        ToggleMap.TryToBool("1").Should().Be(true);
    }

    [Fact]
    public void ToBool_numeric_nonzero_maps_to_true()
    {
        ToggleMap.ToBool(1.0).Should().Be(true);
        ToggleMap.ToBool(255.0).Should().Be(true);
        ToggleMap.ToBool(-1.0).Should().Be(true);
    }

    [Fact]
    public void ToBool_numeric_zero_maps_to_false()
    {
        ToggleMap.ToBool(0.0).Should().Be(false);
    }

    [Fact]
    public void ToBool_bool_true_maps_to_true()
    {
        ToggleMap.ToBool(true).Should().Be(true);
    }

    [Fact]
    public void ToBool_bool_false_maps_to_false()
    {
        ToggleMap.ToBool(false).Should().Be(false);
    }

    [Theory]
    [InlineData("MAYBE")]
    [InlineData("unknown")]
    [InlineData("2")]
    [InlineData("yes_no")]
    [InlineData("toggle")]
    public void TryToBool_returns_null_for_unrecognised_vendor_value(string unknownValue)
    {
        ToggleMap.TryToBool(unknownValue).Should().BeNull(
            because: $"'{unknownValue}' is not a documented on/off form — it must not be silently guessed");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryToBool_returns_null_for_null_or_whitespace(string? blankValue)
    {
        ToggleMap.TryToBool(blankValue).Should().BeNull();
    }

    [Fact]
    public void ToBool_strict_throws_FormatException_on_unrecognised_value()
    {
        var act = () => ToggleMap.ToBool("MAYBE");

        act.Should().Throw<FormatException>(
            because: "ToBool is the strict path that fails-fast on unexpected vendor payloads");
    }

    [Fact]
    public void ToBool_strict_does_not_throw_for_recognised_on_form()
    {
        var act = () => ToggleMap.ToBool("ON");

        act.Should().NotThrow();
        ToggleMap.ToBool("ON").Should().Be(true);
    }

    [Fact]
    public void TryToBool_trims_surrounding_whitespace_before_matching()
    {
        ToggleMap.TryToBool("  ON  ").Should().Be(true);
        ToggleMap.TryToBool("  OFF  ").Should().Be(false);
    }
}
