using AwesomeAssertions;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.MatterBridge.Protocol.Tests;

public class TopicsTests
{
    private const string Base = "reeve/adapters/matter-bridge/matter-bridge-1";

    [Fact]
    public void Default_instance_topics_match_the_spec()
    {
        MatterBridgeTopics.Health().Should().Be($"{Base}/health");
        MatterBridgeTopics.ExposeSnapshot().Should().Be($"{Base}/expose/snapshot");
        MatterBridgeTopics.ExposeAdd().Should().Be($"{Base}/expose/add");
        MatterBridgeTopics.ExposeRemove().Should().Be($"{Base}/expose/remove");
        MatterBridgeTopics.EventsState().Should().Be($"{Base}/events/state");

        MatterBridgeTopics.CommandsCanonical().Should().Be($"{Base}/commands/canonical");
        MatterBridgeTopics.CommandsCanonicalResponse("cid-1")
            .Should().Be($"{Base}/commands/canonical/responses/cid-1");
        MatterBridgeTopics.CommandsCanonicalResponsesWildcard()
            .Should().Be($"{Base}/commands/canonical/responses/+");

        MatterBridgeTopics.CommandsScene().Should().Be($"{Base}/commands/scene");
        MatterBridgeTopics.CommandsSceneResponse("cid-2")
            .Should().Be($"{Base}/commands/scene/responses/cid-2");
        MatterBridgeTopics.CommandsSceneResponsesWildcard()
            .Should().Be($"{Base}/commands/scene/responses/+");

        MatterBridgeTopics.CommissioningState().Should().Be($"{Base}/commissioning/state");
        MatterBridgeTopics.CommissioningRequest().Should().Be($"{Base}/commissioning/request");
        MatterBridgeTopics.FabricList().Should().Be($"{Base}/fabric/list");
        MatterBridgeTopics.FabricEvents().Should().Be($"{Base}/fabric/events");
    }

    [Fact]
    public void Instance_segment_is_substituted()
    {
        MatterBridgeTopics.Health("bridge-east")
            .Should().Be("reeve/adapters/matter-bridge/bridge-east/health");
        MatterBridgeTopics.CommandsCanonicalResponse("c9", "bridge-east")
            .Should().Be("reeve/adapters/matter-bridge/bridge-east/commands/canonical/responses/c9");
    }

    [Fact]
    public void Topics_are_rooted_at_the_shared_adapter_root()
    {
        MatterBridgeTopics.Health().Should().StartWith(Reeve.Adapters.Protocol.AdapterTopics.Root + "/");
    }
}
