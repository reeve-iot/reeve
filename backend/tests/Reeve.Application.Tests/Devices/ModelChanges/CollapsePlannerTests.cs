using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class CollapsePlannerTests
{
    private static readonly Guid NewDevice = Guid.Parse("00000000-0000-0000-0000-0000000000a0");
    private static readonly CollapseNewDevice Strip = new(NewDevice, "strip", "outlet.channels", new HashSet<int> { 1, 2, 3 });

    private static CollapseOldSource Old(string externalId, Guid device, int deviceSources = 1,
        params (string ChannelSourceId, int Number)[] channels) =>
        new(externalId, Guid.NewGuid(), device, deviceSources, channels.ToDictionary(c => c.ChannelSourceId, c => c.Number));

    private static IReadOnlyDictionary<string, CollapseOldSource> Index(params CollapseOldSource[] sources) =>
        sources.ToDictionary(source => source.ExternalId);

    private static Guid Device(int n) => Guid.Parse($"00000000-0000-0000-0000-00000000000{n}");

    [Fact]
    public void A_whole_device_replacement_turns_its_toggle_into_the_new_channel()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", 2)], [], Index(Old("plug-1", Device(1))));

        plan.Devices.Should().ContainSingle().Which.Should().Match<CollapseDevicePlan>(device =>
            device.OldDeviceId == Device(1) && device.RetireDevice && device.Mappings.Count == 1);
        plan.MapKey(Device(1), "light.isOn").Should().Be("outlet.channels[2].isOn");
        plan.MapKey(Device(1), "outlet.channels[0].isOn").Should().BeNull("a channel key needs a channel mapping");
    }

    [Fact]
    public void A_whole_device_replacement_leaves_metrics_it_has_no_channel_member_for_unmapped()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", 1)], [], Index(Old("plug-1", Device(1))));

        plan.MapKey(Device(1), "outlet.power.power").Should().BeNull();
    }

    [Fact]
    public void A_channel_replacement_by_number_rewrites_only_that_channel()
    {
        var plan = CollapsePlanner.Plan(Strip,
            [new("gang", null, 0, "strip", 3), new("gang", null, 1, "strip", 1)], [], Index(Old("gang", Device(1))));

        plan.MapKey(Device(1), "switch.channels[0].isOn").Should().Be("outlet.channels[3].isOn");
        plan.MapKey(Device(1), "switch.channels[1].isOn").Should().Be("outlet.channels[1].isOn");
        plan.MapKey(Device(1), "switch.channels[2].isOn").Should().BeNull();
        plan.MapLabel(Device(1), "switch.channels", 1).Should().Be(("outlet.channels", 1));
        plan.MapLabel(Device(1), "switch.channels", 5).Should().BeNull();
    }

    [Fact]
    public void A_channel_replacement_by_source_id_resolves_the_number_from_the_old_descriptor()
    {
        var old = Old("gang", Device(1), 1, ("ep-7", 4));

        var plan = CollapsePlanner.Plan(Strip, [new("gang", "ep-7", null, "strip", 2)], [], Index(old));

        plan.MapKey(Device(1), "switch.channels[4].isOn").Should().Be("outlet.channels[2].isOn");
    }

    [Fact]
    public void The_stable_channel_source_id_wins_over_a_stale_number()
    {
        var old = Old("gang", Device(1), 1, ("ep-7", 4));

        var plan = CollapsePlanner.Plan(Strip, [new("gang", "ep-7", 9, "strip", 2)], [], Index(old));

        plan.MapKey(Device(1), "switch.channels[4].isOn").Should().Be("outlet.channels[2].isOn");
        plan.MapKey(Device(1), "switch.channels[9].isOn").Should().BeNull();
    }

    [Fact]
    public void Several_old_devices_collapse_into_distinct_channels_of_one_device()
    {
        var plan = CollapsePlanner.Plan(Strip,
            [new("plug-b", null, null, "strip", 2), new("plug-a", null, null, "strip", 1)], [],
            Index(Old("plug-a", Device(1)), Old("plug-b", Device(2))));

        plan.Devices.Select(device => device.OldDeviceId).Should().Equal(Device(1), Device(2));
        plan.MapKey(Device(1), "light.isOn").Should().Be("outlet.channels[1].isOn");
        plan.MapKey(Device(2), "light.isOn").Should().Be("outlet.channels[2].isOn");
        plan.MapKey(Device(3), "light.isOn").Should().BeNull("a device outside the collapse is not rewritten");
    }

    [Fact]
    public void An_old_device_that_keeps_another_source_loses_the_source_but_not_its_references()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", 1)], [],
            Index(Old("plug-1", Device(1), deviceSources: 2)));

        var device = plan.Devices.Should().ContainSingle().Subject;
        device.RetireDevice.Should().BeFalse();
        device.RemovedSources.Should().ContainSingle();
        device.Mappings.Should().BeEmpty();
        plan.MapKey(Device(1), "light.isOn").Should().BeNull();
    }

    [Fact]
    public void An_old_device_whose_every_source_is_replaced_is_retired()
    {
        var plan = CollapsePlanner.Plan(Strip,
            [new("plug-a", null, null, "strip", 1), new("plug-b", null, 0, "strip", 2)], [],
            Index(Old("plug-a", Device(1), deviceSources: 2), Old("plug-b", Device(1), deviceSources: 2)));

        var device = plan.Devices.Should().ContainSingle().Subject;
        device.RetireDevice.Should().BeTrue();
        device.RemovedSources.Should().HaveCount(2);
    }

    [Fact]
    public void A_replacement_for_another_new_source_is_not_this_collapse()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "other-strip", 1)], [], Index(Old("plug-1", Device(1))));

        plan.Devices.Should().BeEmpty();
        plan.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void A_source_that_is_already_gone_makes_the_collapse_a_no_op()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", 1)], ["plug-1"], Index());

        plan.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void A_source_cannot_be_replaced_by_its_own_device()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", 1)], [], Index(Old("plug-1", NewDevice)));

        plan.IsEmpty.Should().BeTrue();
    }

    [Theory]
    [InlineData(7)]
    [InlineData(-1)]
    public void A_channel_the_new_descriptor_does_not_declare_removes_the_source_but_maps_nothing(int newChannel)
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", newChannel)], [], Index(Old("plug-1", Device(1))));

        plan.Devices.Should().ContainSingle().Which.Mappings.Should().BeEmpty();
        plan.Ignored.Should().ContainSingle();
        plan.MapKey(Device(1), "light.isOn").Should().BeNull();
    }

    [Fact]
    public void A_new_descriptor_without_a_channel_capability_maps_nothing()
    {
        var plan = CollapsePlanner.Plan(new CollapseNewDevice(NewDevice, "strip", null, new HashSet<int>()),
            [new("plug-1", null, null, "strip", 1)], [], Index(Old("plug-1", Device(1))));

        plan.Devices.Should().ContainSingle().Which.Mappings.Should().BeEmpty();
        plan.Ignored.Should().ContainSingle();
    }

    [Fact]
    public void A_channel_source_id_the_old_descriptor_does_not_know_maps_nothing()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("gang", "ep-unknown", null, "strip", 1)], [], Index(Old("gang", Device(1))));

        plan.Devices.Should().ContainSingle().Which.Mappings.Should().BeEmpty();
        plan.Ignored.Should().ContainSingle();
    }

    [Fact]
    public void Two_old_channels_cannot_land_on_one_new_channel()
    {
        var plan = CollapsePlanner.Plan(Strip,
            [new("plug-a", null, null, "strip", 1), new("plug-b", null, null, "strip", 1)], [],
            Index(Old("plug-a", Device(1)), Old("plug-b", Device(2))));

        plan.MapKey(Device(1), "light.isOn").Should().Be("outlet.channels[1].isOn");
        plan.MapKey(Device(2), "light.isOn").Should().BeNull();
        plan.Devices.Should().HaveCount(2, "the second source is still replaced, only its references are not carried");
        plan.Ignored.Should().ContainSingle();
    }

    [Fact]
    public void The_same_old_channel_cannot_map_twice()
    {
        var plan = CollapsePlanner.Plan(Strip,
            [new("gang", null, 0, "strip", 1), new("gang", null, 0, "strip", 2)], [], Index(Old("gang", Device(1))));

        plan.MapKey(Device(1), "switch.channels[0].isOn").Should().Be("outlet.channels[1].isOn");
        plan.Ignored.Should().ContainSingle();
    }

    [Fact]
    public void A_source_named_only_in_the_summary_is_replaced_without_a_mapping()
    {
        var plan = CollapsePlanner.Plan(Strip, [], ["plug-1"], Index(Old("plug-1", Device(1))));

        var device = plan.Devices.Should().ContainSingle().Subject;
        device.RetireDevice.Should().BeTrue();
        device.Mappings.Should().BeEmpty();
        plan.MapKey(Device(1), "light.isOn").Should().BeNull();
    }

    [Fact]
    public void Button_indexes_follow_their_channel_on_a_scene_controller()
    {
        var controller = new CollapseNewDevice(NewDevice, "remote", "scenecontroller.channels", new HashSet<int> { 10, 11 });
        var plan = CollapsePlanner.Plan(controller, [new("button", null, 0, "remote", 11)], [], Index(Old("button", Device(1))));

        plan.MapButton(Device(1), 0).Should().Be(11);
        plan.MapButton(Device(1), 1).Should().BeNull();
        CollapsePlanner.Plan(Strip, [new("button", null, 0, "strip", 1)], [], Index(Old("button", Device(1))))
            .MapButton(Device(1), 0).Should().BeNull("a strip has no buttons");
    }

    [Fact]
    public void A_replacement_that_names_a_source_of_the_reporting_device_is_reported_as_ignored()
    {
        var own = Old("own-twin", NewDevice);

        var plan = CollapsePlanner.Plan(Strip, [new("own-twin", null, null, "strip", 1)], [], Index(own));

        plan.IsEmpty.Should().BeTrue();
        plan.Ignored.Should().ContainSingle().Which.Should().Contain("own-twin");
    }

    [Fact]
    public void A_device_replaced_whole_takes_its_labels_onto_the_one_channel_that_stands_in_for_it()
    {
        var plan = CollapsePlanner.Plan(Strip, [new("plug-1", null, null, "strip", 2)], [], Index(Old("plug-1", Device(1))));

        plan.MapLabel(Device(1), "light.channels", 0).Should().Be(("outlet.channels", 2));
    }

    [Fact]
    public void A_button_less_trigger_has_a_target_only_for_a_whole_device_that_became_a_scene_controller_channel()
    {
        var controller = new CollapseNewDevice(NewDevice, "strip", "scenecontroller.channels", new HashSet<int> { 1, 2 });
        var whole = CollapsePlanner.Plan(controller, [new("remote", null, null, "strip", 2)], [], Index(Old("remote", Device(1))));
        var perChannel = CollapsePlanner.Plan(controller, [new("remote", null, 0, "strip", 1)], [], Index(Old("remote", Device(1))));

        whole.MapWholeDeviceButton(Device(1)).Should().Be(2);
        perChannel.MapWholeDeviceButton(Device(1)).Should().BeNull();
        CollapsePlanner.Plan(Strip, [new("remote", null, null, "strip", 2)], [], Index(Old("remote", Device(1))))
            .MapWholeDeviceButton(Device(1)).Should().BeNull();
    }
}
