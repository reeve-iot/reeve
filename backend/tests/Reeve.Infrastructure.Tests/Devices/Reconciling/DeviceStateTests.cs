using AwesomeAssertions;
using Reeve.Domain.Entities;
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
        new(Guid.Empty, instance, externalId, priority, type);

    private static PluginDeviceOwnershipIndex IndexOf(DeviceState state)
    {
        var view = new FakeDeviceView();
        view.Set(state);
        return view.Index;
    }

    [Fact]
    public void A_full_load_names_every_device_and_indexes_every_source()
    {
        var state = DeviceState.Load(
            [
                Row(DeviceA, "Door", Src(Instance, "lock-1"), Src(Other, "lock-2", priority: 1, type: "light")),
                Row(DeviceB, "Retired"),
            ]);

        state.NameOf(DeviceA).Should().Be("Door");
        state.NameOf(DeviceB).Should().Be("Retired");
        state.NameOf(Guid.Empty).Should().BeNull();
        state.NameOf(Guid.NewGuid()).Should().BeNull();
        state.DeviceIds.Should().BeEquivalentTo([DeviceA, DeviceB]);

        var index = IndexOf(state);
        index.TryGet(Instance, "lock-1", out var first).Should().BeTrue();
        first.LogicalDeviceId.Should().Be(DeviceA);
        index.TryGet(Other, "lock-2", out var second).Should().BeTrue();
        second.DeviceType.Should().Be("light");
        index.TryGetByLogicalId(DeviceB, out _).Should().BeFalse("a retired device owns no source");
    }

    [Fact]
    public void A_removed_device_is_still_known_by_its_last_name_until_it_returns()
    {
        var present = DeviceState.Load([Row(DeviceA, "Door"), Row(DeviceB, "Window")]);
        var renamed = DeviceState.Load([Row(DeviceA, "Front door"), Row(DeviceB, "Window")], present);
        var removed = DeviceState.Load([Row(DeviceB, "Window")], renamed);
        var later = DeviceState.Load([Row(DeviceB, "Skylight")], removed);
        var returned = DeviceState.Load([Row(DeviceA, "Gate"), Row(DeviceB, "Skylight")], later);

        later.NameOf(DeviceA).Should().BeNull();
        later.LastNameOf(DeviceA).Should().Be("Front door");
        later.LastNameOf(DeviceB).Should().Be("Skylight");
        later.LastNameOf(DeviceC).Should().BeNull();
        later.DeviceIds.Should().Equal(DeviceB);
        returned.LastNameOf(DeviceA).Should().Be("Gate");
    }

    [Fact]
    public void A_device_that_did_not_change_keeps_its_record_object()
    {
        DeviceRow[] Rows(string window) => [Row(DeviceA, "Door", Src(Instance, "lock-1"), Src(Other, "lock-2", priority: 1)), Row(DeviceB, window)];
        var before = DeviceState.Load(Rows("Window"));

        var after = DeviceState.Load(Rows("Skylight"), before);

        after.Devices[DeviceA].Should().BeSameAs(before.Devices[DeviceA]);
        after.Devices[DeviceB].Should().NotBeSameAs(before.Devices[DeviceB]);
    }

    private static BasicTilePreferences Preferences(
        string quickAction = "auto", string[]? stateLine = null, BasicTileVisibility visibility = BasicTileVisibility.Shown,
        BasicTilePresentation presentsAs = BasicTilePresentation.Auto) =>
        new(quickAction, stateLine, visibility, presentsAs);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reload_of_unchanged_tile_preferences_keeps_the_record_object(bool hasStateLine)
    {
        DeviceRow Read() => Row(DeviceA, "Door") with
        {
            RoomId = DeviceC,
            ExcludeFromAverageTemperature = true,
            BasicTilePreferences = Preferences(stateLine: hasStateLine ? ["lock.state", "battery.level"] : null),
            ReplacedByDeviceId = DeviceB,
        };
        var before = DeviceState.Load([Read()]);

        var after = DeviceState.Load([Read()], before);

        after.Devices[DeviceA].Should().BeSameAs(before.Devices[DeviceA]);
    }

    [Fact]
    public void Everything_a_device_detail_shows_of_the_device_gives_it_a_new_record_object()
    {
        var row = Row(DeviceA, "Door") with { BasicTilePreferences = Preferences(stateLine: ["lock.state"]) };
        DeviceRow[] changed =
        [
            row with { RoomId = DeviceC },
            row with { ExcludeFromAverageTemperature = true },
            row with { ReplacedByDeviceId = DeviceB },
            row with { BasicTilePreferences = null },
            row with { BasicTilePreferences = Preferences(stateLine: ["battery.level"]) },
            row with { BasicTilePreferences = Preferences(stateLine: ["lock.state", "battery.level"]) },
            row with { BasicTilePreferences = Preferences() },
            row with { BasicTilePreferences = Preferences("none", ["lock.state"]) },
            row with { BasicTilePreferences = Preferences(stateLine: ["lock.state"], visibility: BasicTileVisibility.Hidden) },
            row with { BasicTilePreferences = Preferences(stateLine: ["lock.state"], presentsAs: BasicTilePresentation.Light) },
        ];
        var before = DeviceState.Load([row]);

        foreach (var next in changed)
        {
            DeviceState.Load([next], before).Devices[DeviceA].Should().NotBeSameAs(before.Devices[DeviceA], "{0} differs", next);
        }
    }

    [Fact]
    public void Everything_an_ingest_view_is_built_from_gives_the_device_a_new_record_object()
    {
        var source = Src(Instance, "lock-1");
        var row = Row(DeviceA, "Door", source);
        DeviceRow[] changed =
        [
            row with { DeviceType = "Switch" },
            row with { FreshnessTtlSecondsOverride = 30 },
            row with { CriticalCapabilityKeysJson = """["lock.state"]""" },
            row with { FailoverPolicy = FailoverPolicy.Sticky },
            row with { Sources = [source with { Id = Guid.NewGuid() }] },
            row with { Sources = [source with { PluginInstanceId = Other }] },
            row with { Sources = [source with { ExternalId = "lock-2" }] },
            row with { Sources = [source with { Priority = 1 }] },
            row with { Sources = [source with { DeviceType = "light" }] },
            row with { Sources = [] },
        ];
        var before = DeviceState.Load([row]);

        foreach (var next in changed)
        {
            DeviceState.Load([next], before).Devices[DeviceA].Should().NotBeSameAs(before.Devices[DeviceA], "{0} differs", next);
        }
    }

    [Fact]
    public void A_device_missing_from_the_rows_is_gone_from_names_and_index()
    {
        var before = DeviceState.Load(
            [Row(DeviceA, "Door", Src(Instance, "lock-1")), Row(DeviceB, "Window", Src(Instance, "win-1"))]);

        var after = DeviceState.Load([Row(DeviceB, "Window", Src(Instance, "win-1"))], before);

        after.NameOf(DeviceA).Should().BeNull();
        after.DeviceIds.Should().BeEquivalentTo([DeviceB]);
        IndexOf(after).TryGet(Instance, "lock-1", out _).Should().BeFalse();
    }

    [Fact]
    public void A_source_moved_between_two_devices_is_indexed_under_its_new_device()
    {
        var before = DeviceState.Load(
            [Row(DeviceA, "A", Src(Instance, "moved")), Row(DeviceB, "B", Src(Other, "stays"))]);

        var after = DeviceState.Load(
            [Row(DeviceA, "A"), Row(DeviceB, "B", Src(Other, "stays"), Src(Instance, "moved", priority: 1))], before);

        var index = IndexOf(after);
        index.TryGet(Instance, "moved", out var owned).Should().BeTrue();
        owned.LogicalDeviceId.Should().Be(DeviceB);
        index.TryGetByLogicalId(DeviceA, out _).Should().BeFalse();
    }

    [Fact]
    public void A_build_that_indexes_one_source_twice_is_refused()
    {
        var act = () => DeviceState.Load(
            [Row(DeviceA, "A", Src(Instance, "taken")), Row(DeviceB, "B", Src(Instance, "taken"))]);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("taken");
    }

    [Fact]
    public void Two_instances_with_one_external_id_load_as_two_sources()
    {
        var state = DeviceState.Load(
            [Row(DeviceA, "A", Src(Instance, "shared")), Row(DeviceB, "B", Src(Other, "shared"))]);

        var index = IndexOf(state);
        index.TryGet(Instance, "shared", out var first).Should().BeTrue();
        index.TryGet(Other, "shared", out var second).Should().BeTrue();
        first.LogicalDeviceId.Should().Be(DeviceA);
        second.LogicalDeviceId.Should().Be(DeviceB);
        state.DeviceIds.Should().NotContain(DeviceC);
    }
}
