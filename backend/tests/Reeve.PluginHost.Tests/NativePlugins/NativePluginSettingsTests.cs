using AwesomeAssertions;
using Reeve.PluginHost.NativePlugins;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class NativePluginSettingsTests
{
    [Theory]
    [InlineData("64", 64L << 20)]
    [InlineData("0", 0L)]
    [InlineData("4096", 4096L << 20)]
    public void The_memory_limit_is_read_in_mebibytes(string text, long bytes)
    {
        NativePluginSettings.TryRead(_ => text, out var settings, out _).Should().BeTrue();

        settings!.MemoryLimitBytes.Should().Be(bytes);
    }

    [Fact]
    public void A_pool_without_the_setting_still_limits_the_memory()
    {
        NativePluginSettings.TryRead(_ => null, out var settings, out _).Should().BeTrue();

        settings!.MemoryLimitBytes.Should().BePositive();
    }

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("512M")]
    [InlineData("1.5")]
    [InlineData("99999999999")]
    public void A_limit_that_is_no_whole_number_is_refused_by_the_name_of_the_variable(string text)
    {
        NativePluginSettings.TryRead(_ => text, out _, out var error).Should().BeFalse();

        error.Should().Contain(NativePluginSettings.MemoryLimitVariable);
    }
}
