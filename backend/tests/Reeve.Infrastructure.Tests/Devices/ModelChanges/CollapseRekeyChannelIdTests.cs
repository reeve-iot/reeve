using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseRekeyChannelIdTests
{
    [Fact]
    public void A_channel_id_that_two_capabilities_share_names_no_channel_but_a_unique_one_still_does()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new("a", CapabilityKind.Channel, true, "a") { Channels = [new ChannelDeclaration(1, "ep1", "One"), new ChannelDeclaration(3, "ep3", "Three")] },
            new("b", CapabilityKind.Channel, true, "b") { Channels = [new ChannelDeclaration(2, "ep1", "Two")] },
        ]);

        var map = CollapseRekey.ChannelNumbersBySourceId(descriptor);

        map.Should().NotContainKey("ep1");
        map.Should().Contain("ep3", 3);
    }
}
