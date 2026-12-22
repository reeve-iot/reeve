using AwesomeAssertions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

public sealed class PluginInstanceManagerRemedyTests
{
    [Fact]
    public void GetArtifactRejected_returns_reason_after_Mark_and_null_before()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();

        manager.GetArtifactRejected(instanceId).Should().BeNull(
            "an instance no one has rejected has no rejected-artifact reason");

        manager.MarkArtifactRejected(instanceId, "echo_mismatch");

        manager.GetArtifactRejected(instanceId).Should().Be("echo_mismatch",
            "Mark must record the refusal verbatim, since it is all the operator gets to act on");
    }

    [Fact]
    public void MarkArtifactRejected_overwrites_a_prior_reason_for_the_same_instance()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();

        manager.MarkArtifactRejected(instanceId, "first");
        manager.MarkArtifactRejected(instanceId, "second");

        manager.GetArtifactRejected(instanceId).Should().Be("second",
            "the latest refusal supersedes the earlier one");
    }

    [Fact]
    public void A_later_host_upgrade_judgement_replaces_a_rejection()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();

        manager.MarkArtifactRejected(instanceId, "echo_mismatch");
        manager.MarkHostUpgradeRequired(instanceId, "incompatible host version");

        manager.GetHostUpgradeRequired(instanceId).Should().Be("incompatible host version");
        manager.GetArtifactRejected(instanceId).Should().BeNull();
    }

    [Fact]
    public void An_install_that_needs_nothing_forgets_the_badge()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();
        manager.MarkArtifactRejected(instanceId, "echo_mismatch");

        manager.ClearRemedy(instanceId);

        manager.GetHostUpgradeRequired(instanceId).Should().BeNull();
        manager.GetArtifactRejected(instanceId).Should().BeNull(
            "a later version registered cleanly, so the refusal no longer describes the installed one");
    }
}
