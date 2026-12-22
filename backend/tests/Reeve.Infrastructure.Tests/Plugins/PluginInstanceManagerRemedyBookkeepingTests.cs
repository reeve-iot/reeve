using AwesomeAssertions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerRemedyBookkeepingTests
{
    [Fact]
    public void A_newer_remedy_replaces_the_older_one()
    {
        var manager = TestPluginInstanceManagers.Build();
        var instanceId = Guid.NewGuid();

        manager.MarkArtifactRejected(instanceId, "echo_mismatch");
        manager.MarkRequiresRestart(instanceId, "swap bracket");

        manager.GetRequiresRestart(instanceId).Should().Be("swap bracket");
        manager.GetArtifactRejected(instanceId).Should().BeNull(
            "the card would otherwise prescribe two different actions for one instance");
        manager.GetHostUpgradeRequired(instanceId).Should().BeNull();
    }
}
