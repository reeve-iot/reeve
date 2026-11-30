using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.Reconciling;

public sealed class DeviceStateTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid DeviceC = Guid.Parse("00000000-0000-0000-0000-0000000000b3");

    private static DeviceRow Row(Guid id, string name, params SourceRow[] sources) => new(id, name, "Light", null, [.. sources]);

    private static SourceRow Src(Guid instance, string externalId, int priority = 0, string type = "lock") =>
        new(instance, externalId, priority, type);

    private static PluginDeviceOwnershipIndex IndexOf(DeviceState state)
    {
        var index = new PluginDeviceOwnershipIndex();
        index.ReplaceAll(state.Ownership, 0);
        return index;
    }

    [Fact]
    public void A_full_load_names_every_device_and_indexes_every_source()
    {
        var state = DeviceState.Load(
            [
                Row(DeviceA, "Door", Src(Instance, "lock-1"), Src(Other, "lock-2", priority: 1, type: "light")),
                Row(DeviceB, "Retired"),
            ],
            build: 1, threshold: 0);

        state.NameOf(DeviceA).Should().Be("Door");
        state.NameOf(DeviceB).Should().Be("Retired");
        state.NameOf(Guid.Empty).Should().BeNull();
        state.NameOf(Guid.NewGuid()).Should().BeNull();
        state.DeviceIds.Should().BeEquivalentTo([DeviceA, DeviceB]);
        state.VersionOf(DeviceA).Should().Be(1);
        state.VersionOf(Guid.NewGuid()).Should().Be(0);

        var index = IndexOf(state);
        index.TryGet(Instance, "lock-1", out var first).Should().BeTrue();
        first.LogicalDeviceId.Should().Be(DeviceA);
        index.TryGet(Other, "lock-2", out var second).Should().BeTrue();
        second.DeviceType.Should().Be("light");
        index.TryGetByLogicalId(DeviceB, out _).Should().BeFalse("a retired device owns no source");
    }

    [Fact]
    public void A_hinted_reload_replaces_the_hinted_devices_and_keeps_the_others()
    {
        var before = DeviceState.Load(
            [Row(DeviceA, "Door", Src(Instance, "lock-1")), Row(DeviceB, "Window", Src(Instance, "win-1"))],
            build: 1, threshold: 0);

        var after = before.WithReloaded(
            new HashSet<Guid> { DeviceA },
            [Row(DeviceA, "Front door", Src(Instance, "lock-1b"))],
            build: 2, threshold: 5);

        after.NameOf(DeviceA).Should().Be("Front door");
        after.NameOf(DeviceB).Should().Be("Window");
        var index = IndexOf(after);
        index.TryGet(Instance, "lock-1", out _).Should().BeFalse("the old source of a reloaded device is gone");
        index.TryGet(Instance, "lock-1b", out _).Should().BeTrue();
        index.TryGet(Instance, "win-1", out _).Should().BeTrue();
        after.Build.Should().Be(2);
        after.OverlayThreshold.Should().Be(5);
    }

    [Fact]
    public void A_hinted_reload_gives_the_reloaded_devices_a_new_version_and_keeps_the_others()
    {
        var before = DeviceState.Load([Row(DeviceA, "Door"), Row(DeviceB, "Window")], build: 1, threshold: 0);

        var after = before.WithReloaded(new HashSet<Guid> { DeviceA }, [Row(DeviceA, "Door")], build: 2, threshold: 0);

        after.VersionOf(DeviceA).Should().Be(2);
        after.VersionOf(DeviceB).Should().Be(1);
        after.Should().NotBeSameAs(before);
    }

    [Fact]
    public void A_hinted_device_missing_from_the_snapshot_is_gone_from_names_and_index()
    {
        var before = DeviceState.Load(
            [Row(DeviceA, "Door", Src(Instance, "lock-1")), Row(DeviceB, "Window", Src(Instance, "win-1"))],
            build: 1, threshold: 0);

        var after = before.WithReloaded(new HashSet<Guid> { DeviceA }, [], build: 2, threshold: 0);

        after.NameOf(DeviceA).Should().BeNull();
        after.DeviceIds.Should().BeEquivalentTo([DeviceB]);
        after.VersionOf(DeviceA).Should().Be(0);
        IndexOf(after).TryGet(Instance, "lock-1", out _).Should().BeFalse();
    }

    [Fact]
    public void A_source_moved_between_two_hinted_devices_is_indexed_under_its_new_device()
    {
        var before = DeviceState.Load(
            [Row(DeviceA, "A", Src(Instance, "moved")), Row(DeviceB, "B", Src(Other, "stays"))],
            build: 1, threshold: 0);

        var after = before.WithReloaded(
            new HashSet<Guid> { DeviceA, DeviceB },
            [Row(DeviceA, "A"), Row(DeviceB, "B", Src(Other, "stays"), Src(Instance, "moved", priority: 1))],
            build: 2, threshold: 0);

        var index = IndexOf(after);
        index.TryGet(Instance, "moved", out var owned).Should().BeTrue();
        owned.LogicalDeviceId.Should().Be(DeviceB);
        index.TryGetByLogicalId(DeviceA, out _).Should().BeFalse();
    }

    [Fact]
    public void A_hinted_build_that_indexes_one_source_twice_is_refused()
    {
        var before = DeviceState.Load(
            [Row(DeviceA, "A", Src(Instance, "taken")), Row(DeviceB, "B")],
            build: 1, threshold: 0);

        var act = () => before.WithReloaded(
            new HashSet<Guid> { DeviceB },
            [Row(DeviceB, "B", Src(Instance, "taken"))],
            build: 2, threshold: 0);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("taken");
    }

    [Fact]
    public void Two_instances_with_one_external_id_load_as_two_sources()
    {
        var state = DeviceState.Load(
            [Row(DeviceA, "A", Src(Instance, "shared")), Row(DeviceB, "B", Src(Other, "shared"))],
            build: 1, threshold: 0);

        var index = IndexOf(state);
        index.TryGet(Instance, "shared", out var first).Should().BeTrue();
        index.TryGet(Other, "shared", out var second).Should().BeTrue();
        first.LogicalDeviceId.Should().Be(DeviceA);
        second.LogicalDeviceId.Should().Be(DeviceB);
        state.DeviceIds.Should().NotContain(DeviceC);
    }
}
