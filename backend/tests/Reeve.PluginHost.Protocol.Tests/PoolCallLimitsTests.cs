using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolCallLimitsTests
{
    [Fact]
    public void A_message_within_the_limit_is_kept_and_nothing_stays_nothing()
    {
        var message = new string('a', PoolCallLimits.MaxErrorMessageLength);

        PoolCallLimits.CutMessage(message).Should().Be(message);
        PoolCallLimits.CutMessage(null).Should().BeNull();
    }

    [Fact]
    public void A_longer_message_is_cut_to_the_limit()
    {
        var message = new string('a', PoolCallLimits.MaxErrorMessageLength + 500);

        PoolCallLimits.CutMessage(message).Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public void A_cut_never_splits_a_surrogate_pair()
    {
        var message = new string('a', PoolCallLimits.MaxErrorMessageLength - 1) + "\U0001F600" + "tail";

        var cut = PoolCallLimits.CutMessage(message);

        cut.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength - 1);
        char.IsHighSurrogate(cut![^1]).Should().BeFalse();
    }
}
