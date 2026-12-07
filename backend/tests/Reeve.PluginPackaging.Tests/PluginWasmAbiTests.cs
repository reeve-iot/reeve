using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginWasmAbiTests
{
    [Theory]
    [InlineData("1.0.0", true)]
    [InlineData("1.4.2", true)]
    [InlineData("1", true)]
    [InlineData("1.0", true)]
    [InlineData("0.9.0", false)]
    [InlineData("0.2.0", false)]
    [InlineData("0", false)]
    [InlineData("2.0.0", false)]
    [InlineData("99.0", false)]
    [InlineData("reeve-wasm-abi@1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_current_major_is_supported(string? abi, bool expected)
    {
        PluginWasmAbi.IsSupportedAbiVersion(abi).Should().Be(expected);
    }
}
