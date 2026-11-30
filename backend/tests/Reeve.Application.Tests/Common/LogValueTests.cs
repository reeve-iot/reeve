using AwesomeAssertions;
using Reeve.Application.Common;

namespace Reeve.Application.Tests.Common;

public sealed class LogValueTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("hue-bridge", "hue-bridge")]
    [InlineData("a\nb", "a\\nb")]
    [InlineData("flow-1\r\n[ERR] forged", "flow-1\\r\\n[ERR] forged")]
    public void Safe_escapes_line_breaks(string? value, string? expected) =>
        LogValue.Safe(value).Should().Be(expected);
}
