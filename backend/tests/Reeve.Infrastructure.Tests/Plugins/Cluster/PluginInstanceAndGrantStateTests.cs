using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginInstanceAndGrantStateTests
{
    private const string Type = "acme.driver";

    private static PluginInstanceState Instances(PluginInstanceState? previous, params (Guid Id, bool Enabled, long Revision)[] rows) =>
        PluginInstanceState.Build(rows.Select(row => (row.Id, Type, row.Enabled, row.Revision)), previous);

    [Fact]
    public void An_unchanged_instance_keeps_the_object_of_the_previous_state_and_a_changed_one_does_not()
    {
        var kept = Guid.NewGuid();
        var moved = Guid.NewGuid();
        var first = Instances(null, (kept, true, 1), (moved, true, 1));

        var second = Instances(first, (kept, true, 1), (moved, false, 1));

        ReferenceEquals(second.KeyState(kept), first.KeyState(kept)).Should().BeTrue();
        ReferenceEquals(second.KeyState(moved), first.KeyState(moved)).Should().BeFalse();
    }

    [Fact]
    public void An_instance_with_no_row_reads_as_gone_and_a_removed_row_counts_as_changed()
    {
        var removed = Guid.NewGuid();
        var first = Instances(null, (removed, true, 1));

        var second = Instances(first);

        ReferenceEquals(second.KeyState(removed), PluginInstanceRowState.Gone).Should().BeTrue();
        second.MembershipDiffers(first).Should().BeTrue();
    }

    [Fact]
    public void A_changed_setting_is_not_a_change_of_membership()
    {
        var id = Guid.NewGuid();
        var first = Instances(null, (id, true, 1));

        Instances(first, (id, false, 2)).MembershipDiffers(first).Should().BeFalse();
    }

    private static PluginGrant Grant(Guid repository, string typeId, params string[] codes) =>
        new(repository, typeId, codes, [], [], DateTimeOffset.UtcNow);

    [Fact]
    public async Task The_grant_store_answers_the_committed_row_for_the_type_whatever_its_case()
    {
        var repository = Guid.NewGuid();
        var store = new GenerationPluginGrantStore(PluginGrantState.Build([Grant(repository, "Acme.Driver", "devices.read")], null));

        var row = await store.LoadAsync(repository, "  acme.DRIVER ", CancellationToken.None);

        row!.Value.Codes.Should().Equal("devices.read");
    }

    [Fact]
    public async Task The_grant_store_answers_no_row_for_a_source_or_type_with_none()
    {
        var repository = Guid.NewGuid();
        var store = new GenerationPluginGrantStore(PluginGrantState.Build([Grant(repository, Type, "devices.read")], null));

        (await store.LoadAsync(Guid.NewGuid(), Type, CancellationToken.None)).Should().BeNull();
        (await store.LoadAsync(repository, "acme.other", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public void An_unchanged_type_keeps_the_object_of_the_previous_state_and_a_moved_type_gets_a_new_one()
    {
        var repository = Guid.NewGuid();
        var first = PluginGrantState.Build([Grant(repository, "kept", "a"), Grant(repository, "moved", "a")], null);

        var second = PluginGrantState.Build([Grant(repository, "kept", "a"), Grant(repository, "moved", "b")], first);

        ReferenceEquals(second.Types["kept"], first.Types["kept"]).Should().BeTrue();
        ReferenceEquals(second.Types["moved"], first.Types["moved"]).Should().BeFalse();
    }
}
