using AwesomeAssertions;
using Reeve.Application.Bootstrap;

namespace Reeve.Infrastructure.Tests.Bootstrap;

public sealed class SafeModeStateTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void SafeModeState_is_auto_engaged_only_while_active(bool isActive, bool autoEngaged, bool expected)
    {
        new SafeModeState(isActive, null, autoEngaged).IsAutoEngaged.Should().Be(expected);
    }
}
