using AwesomeAssertions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

public sealed class PluginInstanceManagerRequiresRestartTests
{
    [Fact]
    public void GetRequiresRestart_returns_reason_after_Mark_and_null_before()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();

        manager.GetRequiresRestart(instanceId).Should().BeNull(
            "an instance no one has marked has no pending-restart reason");

        manager.MarkRequiresRestart(instanceId, "native register declined: unsupported SDK 0.5.0");

        manager.GetRequiresRestart(instanceId).Should().Be(
            "native register declined: unsupported SDK 0.5.0",
            "Mark must record the reason verbatim for the operator banner");
    }

    [Fact]
    public void MarkRequiresRestart_overwrites_a_prior_reason_for_the_same_instance()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();

        manager.MarkRequiresRestart(instanceId, "first");
        manager.MarkRequiresRestart(instanceId, "second");

        manager.GetRequiresRestart(instanceId).Should().Be("second",
            "the latest decline reason supersedes the earlier one");
    }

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
    public void A_newer_remedy_replaces_the_older_one()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();

        manager.MarkArtifactRejected(instanceId, "echo_mismatch");
        manager.MarkRequiresRestart(instanceId, "swap bracket");

        manager.GetRequiresRestart(instanceId).Should().Be("swap bracket",
            "v3's judgement is about the version on disk now; v2's refusal is about the one it replaced");
        manager.GetArtifactRejected(instanceId).Should().BeNull(
            "the card would otherwise prescribe two different actions for one instance");
        manager.GetHostUpgradeRequired(instanceId).Should().BeNull();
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
        manager.GetRequiresRestart(instanceId).Should().BeNull();
    }

    [Fact]
    public void An_install_that_needs_nothing_forgets_the_badge()
    {
        var manager = PluginInstanceManagerTestHarness.CreateBare();
        var instanceId = Guid.NewGuid();
        manager.MarkArtifactRejected(instanceId, "echo_mismatch");

        manager.ClearRemedy(instanceId);

        manager.GetRequiresRestart(instanceId).Should().BeNull();
        manager.GetHostUpgradeRequired(instanceId).Should().BeNull();
        manager.GetArtifactRejected(instanceId).Should().BeNull(
            "a later version registered cleanly, so the refusal no longer describes the installed one");
    }
}
