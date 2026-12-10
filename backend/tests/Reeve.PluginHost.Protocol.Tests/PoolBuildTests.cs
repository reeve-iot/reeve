using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolBuildTests
{
    [Fact]
    public void A_build_without_hidden_characters_is_kept()
    {
        PoolBuild.Printable("1.4.0+abc123.def456").Should().Be("1.4.0+abc123.def456");
    }

    [Theory]
    [InlineData("a\r\nb\tc\u001bd\u0085e", "abcde")]
    [InlineData("a\u2028b\u2029c", "abc")]
    [InlineData("a\u202Eb\u200Bc\u2066d\uFEFFe", "abcde")]
    [InlineData("a\U000E0001b\U000E007Fc", "abc")]
    public void Control_separator_and_format_characters_are_removed(string build, string expected)
    {
        PoolBuild.Printable(build).Should().Be(expected);
    }

    [Fact]
    public void A_long_build_is_cut_to_the_limit_after_the_hidden_characters_are_removed()
    {
        var build = "\u202E" + new string('x', 400);

        var printable = PoolBuild.Printable(build);

        printable.Should().Be(new string('x', PoolBuild.MaxPrintableLength));
    }

    [Fact]
    public void A_visible_character_outside_the_basic_plane_survives()
    {
        PoolBuild.Printable("a\U0001F600b").Should().Be("a\U0001F600b");
    }
}
