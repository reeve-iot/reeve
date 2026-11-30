using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginVersionRetentionTests
{
    [Fact]
    public void Update_keeps_the_target_the_replaced_version_and_the_one_before_it()
    {
        var decision = PluginVersionRetention.Decide(["1.0.0", "1.1.0", "1.2.0", "1.3.0"], target: "1.3.0", replaced: "1.2.0");

        decision.Delete.Should().BeEquivalentTo(["1.0.0"]);
        decision.Keep.Should().BeEquivalentTo(["1.1.0", "1.2.0", "1.3.0"]);
    }

    [Fact]
    public void Update_with_a_long_history_deletes_everything_older_than_the_one_before()
    {
        var decision = PluginVersionRetention.Decide(
            ["2.49.0", "7.9.0", "7.10.0", "7.11.0", "7.8.0", "3.0.0"], target: "7.11.0", replaced: "7.10.0");

        decision.Delete.Should().BeEquivalentTo(["2.49.0", "3.0.0", "7.8.0"]);
        decision.Keep.Should().BeEquivalentTo(["7.9.0", "7.10.0", "7.11.0"]);
    }

    [Fact]
    public void Downgrade_never_deletes_the_target_or_the_replaced_version()
    {
        var decision = PluginVersionRetention.Decide(
            ["1.0.0", "1.1.0", "1.2.0", "1.3.0"], target: "1.1.0", replaced: "1.3.0");

        decision.Keep.Should().Contain(["1.1.0", "1.3.0"]);
        decision.Delete.Should().NotContain(["1.1.0", "1.3.0"]);
        decision.Keep.Should().BeEquivalentTo(["1.1.0", "1.2.0", "1.3.0"]);
        decision.Delete.Should().BeEquivalentTo(["1.0.0"]);
    }

    [Fact]
    public void Downgrade_deletes_a_version_above_the_replaced_one()
    {
        var decision = PluginVersionRetention.Decide(
            ["1.0.0", "1.1.0", "1.2.0", "1.4.0"], target: "1.0.0", replaced: "1.2.0");

        decision.Keep.Should().BeEquivalentTo(["1.0.0", "1.1.0", "1.2.0"]);
        decision.Delete.Should().BeEquivalentTo(["1.4.0"]);
    }

    [Fact]
    public void The_target_is_never_the_one_before_even_when_it_is_the_highest_version_below_the_replaced_one()
    {
        var decision = PluginVersionRetention.Decide(["1.0.0", "1.1.0", "1.2.0"], target: "1.1.0", replaced: "1.2.0");

        decision.Keep.Should().BeEquivalentTo(["1.0.0", "1.1.0", "1.2.0"]);
        decision.Delete.Should().BeEmpty();
    }

    [Fact]
    public void First_install_has_nothing_replaced_so_nothing_is_deleted()
    {
        PluginVersionRetention.Decide(["1.0.0"], target: "1.0.0", replaced: null).Delete.Should().BeEmpty();
        PluginVersionRetention.Decide(["0.9.0", "1.0.0"], target: "1.0.0", replaced: " ").Delete.Should().BeEmpty();
    }

    [Fact]
    public void Reinstalling_the_installed_version_replaces_nothing()
    {
        PluginVersionRetention.Decide(["1.0.0", "1.1.0", "1.2.0"], target: "1.2.0", replaced: "1.2.0")
            .Delete.Should().BeEmpty();
    }

    [Fact]
    public void Fewer_than_three_versions_on_disk_delete_nothing()
    {
        PluginVersionRetention.Decide(["1.2.0", "1.3.0"], target: "1.3.0", replaced: "1.2.0")
            .Delete.Should().BeEmpty();
        PluginVersionRetention.Decide(["1.3.0"], target: "1.3.0", replaced: "1.2.0")
            .Delete.Should().BeEmpty();
    }

    [Fact]
    public void A_replaced_version_that_is_not_on_disk_still_orders_the_one_before()
    {
        var decision = PluginVersionRetention.Decide(["1.0.0", "1.1.0", "1.3.0"], target: "1.3.0", replaced: "1.2.0");

        decision.Keep.Should().BeEquivalentTo(["1.1.0", "1.3.0"]);
        decision.Delete.Should().BeEquivalentTo(["1.0.0"]);
    }

    [Fact]
    public void Versions_are_ordered_numerically_not_as_text()
    {
        var decision = PluginVersionRetention.Decide(
            ["1.9.0", "1.10.0", "1.2.0", "1.11.0"], target: "1.11.0", replaced: "1.10.0");

        decision.Keep.Should().BeEquivalentTo(["1.9.0", "1.10.0", "1.11.0"]);
        decision.Delete.Should().BeEquivalentTo(["1.2.0"]);
    }

    [Theory]
    [InlineData("not-a-version", "1.2.0")]
    [InlineData("1.3.0", "not-a-version")]
    public void A_target_or_replaced_version_that_cannot_be_ordered_deletes_nothing(string target, string replaced)
    {
        PluginVersionRetention.Decide(["1.0.0", "1.1.0", "1.2.0", "1.3.0"], target, replaced)
            .Delete.Should().BeEmpty();
    }

    [Fact]
    public void A_directory_whose_name_is_not_a_version_is_left_alone()
    {
        var decision = PluginVersionRetention.Decide(
            ["1.0.0", "1.1.0", "1.2.0", "1.3.0", "scratch"], target: "1.3.0", replaced: "1.2.0");

        decision.Delete.Should().BeEquivalentTo(["1.0.0"]);
        decision.Keep.Should().Contain("scratch");
    }

    [Fact]
    public void Prerelease_orders_below_its_release()
    {
        var decision = PluginVersionRetention.Decide(
            ["1.0.0", "1.1.0-rc.1", "1.1.0", "1.2.0"], target: "1.2.0", replaced: "1.1.0");

        decision.Keep.Should().BeEquivalentTo(["1.1.0-rc.1", "1.1.0", "1.2.0"]);
        decision.Delete.Should().BeEquivalentTo(["1.0.0"]);
    }

    [Theory]
    [InlineData(ReplicaTypeState.LoadedAt, "1.2.0", "1.2.0")]
    [InlineData(ReplicaTypeState.LoadedAtNeedsRestart, "1.2.0", "1.2.0")]
    [InlineData(ReplicaTypeState.RegisteredAtNothingRunning, "1.2.0", "1.2.0")]
    [InlineData(ReplicaTypeState.LoadedAt, "1.3.0", null)]
    [InlineData(ReplicaTypeState.Mixed, "1.2.0", null)]
    [InlineData(ReplicaTypeState.NotRegistered, null, null)]
    [InlineData(ReplicaTypeState.Booting, "1.2.0", null)]
    public void The_replaced_version_is_what_this_replica_ran_before_and_not_the_target(
        ReplicaTypeState state, string? version, string? expected)
    {
        var read = new TypeRuntimeState("acme", state, version, SafeModeCause.Off, []);

        PluginVersionRetention.ReplacedVersion(() => read, target: "1.3.0").Should().Be(expected);
    }

    [Fact]
    public void An_unreadable_state_replaces_nothing()
    {
        PluginVersionRetention.ReplacedVersion(() => throw new InvalidOperationException("unreadable"), "1.3.0")
            .Should().BeNull();
    }
}
