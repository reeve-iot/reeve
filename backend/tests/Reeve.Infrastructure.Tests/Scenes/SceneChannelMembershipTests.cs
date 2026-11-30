using AwesomeAssertions;
using Reeve.Infrastructure.Scenes;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneChannelMembershipTests
{
    [Fact]
    public void Matches_channel_members_against_the_channel_list_key()
    {
        SceneService.IsChannelMemberOf("outlet.channels[1].isOn", "outlet.channels").Should().BeTrue();
        SceneService.IsChannelMemberOf("outlet.channels[1].isOn", "switch.channels").Should().BeFalse();
        SceneService.IsChannelMemberOf("outlet.channels[1].isOff", "outlet.channels").Should().BeFalse();
    }
}
