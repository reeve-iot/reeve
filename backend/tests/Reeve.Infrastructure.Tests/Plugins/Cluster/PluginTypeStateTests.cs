using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginTypeStateTests
{
    private static readonly Guid Repo = Guid.NewGuid();
    private static readonly IReadOnlyList<(string TypeId, DateTimeOffset UninstalledUtc)> NoUninstalls = [];

    private static PluginInstallation Install(string typeId, string version, Guid? repo = null, DateTimeOffset? at = null)
    {
        var installation = new PluginInstallation(repo ?? Repo, typeId, version, Guid.Empty, at ?? DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(new string('a', 64), null);
        return installation;
    }

    [Fact]
    public void An_installation_becomes_an_entry_keyed_by_the_folded_type_id()
    {
        var state = PluginTypeState.Build([Install(" Acme.Driver ", " 1.2.0 ")], NoUninstalls, null);

        var entry = state.Types["acme.driver"];
        entry.TypeId.Should().Be("Acme.Driver");
        entry.InstalledVersion.Should().Be("1.2.0");
        entry.RepositoryId.Should().Be(Repo);
        entry.IsInstalled.Should().BeTrue();
    }

    [Fact]
    public void An_unchanged_entry_keeps_the_previous_object_and_a_changed_one_gets_a_new_object()
    {
        var first = PluginTypeState.Build([Install("acme.a", "1.0.0"), Install("acme.b", "1.0.0")], NoUninstalls, null);

        var second = PluginTypeState.Build([Install("acme.a", "1.0.0"), Install("acme.b", "2.0.0")], NoUninstalls, first);

        second.Types["acme.a"].Should().BeSameAs(first.Types["acme.a"]);
        second.Types["acme.b"].Should().NotBeSameAs(first.Types["acme.b"]);
        second.Types["acme.b"].InstalledVersion.Should().Be("2.0.0");
    }

    [Fact]
    public void A_tombstone_becomes_an_uninstalled_entry()
    {
        var at = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

        var state = PluginTypeState.Build([], [("acme.gone", at)], null);

        var entry = state.Types["acme.gone"];
        entry.IsInstalled.Should().BeFalse();
        entry.UninstalledUtc.Should().Be(at);
        entry.InstalledVersion.Should().BeNull();
        entry.RepositoryId.Should().BeNull();
    }

    [Fact]
    public void An_unchanged_tombstone_keeps_the_previous_object()
    {
        var at = DateTimeOffset.UnixEpoch;
        var first = PluginTypeState.Build([], [("acme.gone", at)], null);

        var second = PluginTypeState.Build([], [("acme.gone", at)], first);

        second.Types["acme.gone"].Should().BeSameAs(first.Types["acme.gone"]);
    }

    [Fact]
    public void Precedence_decides_between_rows_that_differ_only_in_case()
    {
        var older = Install("Acme.Driver", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        var newer = Install("acme.driver", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddHours(1));

        var state = PluginTypeState.Build([older, newer], NoUninstalls, null);

        state.Types.Should().ContainSingle();
        state.Types["acme.driver"].InstalledVersion.Should().Be("2.0.0");
        state.Types["acme.driver"].RepositoryId.Should().Be(newer.RepositoryId);
    }

    [Fact]
    public void A_removed_installation_leaves_no_entry()
    {
        var first = PluginTypeState.Build([Install("acme.a", "1.0.0")], NoUninstalls, null);

        var second = PluginTypeState.Build([], NoUninstalls, first);

        second.Types.Should().BeEmpty();
    }
}
