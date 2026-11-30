using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class ExposureAnnotatorTests
{
    private const string Switch = "switch.channels";
    private const string Outlet = "outlet.channels";
    private const string Buttons = "scenecontroller.channels";
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static CapabilityAvailabilityDescriptor Typed(DeviceType type, string key, bool controllable,
        params (int Number, string? SourceId, bool Controllable)[] gangs) =>
        new(type, gangs.Length == 0 ? [] : [new CapabilityAvailability(key, CapabilityKind.Channel, controllable, "Channels")
            { Channels = gangs.Select(g => new ChannelDeclaration(g.Number, g.SourceId, $"Gang {g.Number}", g.Controllable)).ToArray() }]);

    private static CapabilityAvailabilityDescriptor Sw(params int[] numbers) =>
        Typed(DeviceType.Switch, Switch, true, numbers.Select(n => (n, (string?)$"id{n}", true)).ToArray());

    private static CapabilityAvailabilityDescriptor Gangs(bool controllable, params (int Number, string? SourceId, bool Controllable)[] gangs) =>
        Typed(DeviceType.Switch, Switch, controllable, gangs);

    private static CapabilityAvailabilityDescriptor Remote(params int[] numbers) =>
        Typed(DeviceType.SceneController, Buttons, true, numbers.Select(n => (n, (string?)$"id{n}", true)).ToArray());

    private static CapabilityAvailabilityDescriptor Bare(DeviceType type) => new(type, []);

    private static readonly CapabilityAvailability OnOff = new("light.isOn", CapabilityKind.Toggle, true, "On");

    private static CapabilityAvailabilityDescriptor Lamp() => new(DeviceType.Light, [OnOff]);

    private static ExposureAnnotation Run(CapabilityAvailabilityDescriptor? before, CapabilityAvailabilityDescriptor after,
        Guid? oldId = null, Guid? newId = null, ModelChangePathKind path = ModelChangePathKind.Structural, bool exposed = true,
        bool active = true, DeviceType? oldType = null)
        => ExposureAnnotator.Annotate(before, after, oldType ?? before?.DeviceType ?? DeviceType.Unknown, oldId ?? A, newId ?? oldId ?? A,
            path, exposed, active);

    private static ExposureAnnotationEntry Entry(ExposureChange change, int? number, string? key = Switch, int? next = null)
        => new(key, number, next, change);

    [Fact]
    public void A_device_of_a_type_without_fan_out_has_one_endpoint_whatever_it_declares()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [OnOff, ..Typed(DeviceType.Switch, Switch, true, (1, "a", true), (2, "b", true)).Capabilities]);
        var endpoint = BridgeEndpointSet.Of(descriptor, A).Values.Should().ContainSingle().Subject;
        endpoint.Kind.Should().Be(BridgeEndpointKind.Single);
        endpoint.Controllable.Should().BeNull();
    }

    [Fact]
    public void Every_gang_is_its_own_endpoint_and_a_device_id_keys_all_of_them()
    {
        var first = BridgeEndpointSet.Of(Sw(1, 2, 3), A);
        first.Should().HaveCount(3);
        first.Values.Should().NotBeEmpty().And.OnlyContain(e => e.Kind == BridgeEndpointKind.Channel);
        first.Keys.Should().BeEquivalentTo(BridgeEndpointSet.Of(Sw(3, 2, 1), A).Keys);
        first.Keys.Should().NotIntersectWith(BridgeEndpointSet.Of(Sw(1, 2, 3), B).Keys);
    }

    [Fact]
    public void A_switch_or_outlet_with_no_channels_has_the_default_endpoint_zero_which_is_not_commandable()
    {
        foreach (var descriptor in new[] { Bare(DeviceType.Switch), Bare(DeviceType.Outlet), Typed(DeviceType.Switch, Switch, true) })
        {
            var endpoint = BridgeEndpointSet.Of(descriptor, A).Values.Should().ContainSingle().Subject;
            endpoint.Number.Should().Be(0);
            endpoint.Controllable.Should().BeFalse();
        }
    }

    [Fact]
    public void An_empty_descriptor_gives_the_endpoints_the_bridge_builds_for_its_type()
    {
        foreach (var type in Enum.GetValues<DeviceType>())
        {
            var endpoints = BridgeEndpointSet.Of(Bare(type), A).Values;
            var expected = type switch
            {
                DeviceType.Unknown or DeviceType.Light or DeviceType.Sensor or DeviceType.Coordinator => [],
                DeviceType.Switch or DeviceType.Outlet => [(BridgeEndpointKind.Channel, 0)],
                DeviceType.SceneController => [(BridgeEndpointKind.Button, 0)],
                _ => new[] { (BridgeEndpointKind.Single, 0) },
            };
            endpoints.Select(e => (e.Kind, e.Number)).Should().Equal(expected, $"the bridge's {type} mapper decides");
        }
    }

    [Fact]
    public void A_light_is_exposed_only_while_it_declares_on_off()
    {
        BridgeEndpointSet.Of(Lamp(), A).Should().ContainSingle();
        var dimmerOnly = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Level")]);
        BridgeEndpointSet.Of(dimmerOnly, A).Should().BeEmpty();
    }

    [Fact]
    public void A_gang_is_commandable_only_while_the_capability_and_the_gang_both_are()
    {
        var set = BridgeEndpointSet.Of(Gangs(true, (1, "a", true), (2, "b", false)), A).Values.ToDictionary(e => e.Number, e => e.Controllable);
        set.Should().Contain([KeyValuePair.Create(1, (bool?)true), KeyValuePair.Create(2, (bool?)false)]);
        BridgeEndpointSet.Of(Gangs(false, (1, "a", true)), A).Values.Single().Controllable.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Channel_labels_declare_gangs_that_follow_the_capability(bool controllable)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
            [new CapabilityAvailability(Outlet, CapabilityKind.Channel, controllable, "Channels", ChannelLabels: [new ChannelLabel(1, "One"), new ChannelLabel(2, "Two")])]);
        BridgeEndpointSet.Of(descriptor, A).Values.Select(e => (e.Number, e.Controllable))
            .Should().BeEquivalentTo([(1, (bool?)controllable), (2, (bool?)controllable)]);
    }

    [Fact]
    public void An_empty_channel_list_falls_back_to_the_channel_labels()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability(Switch, CapabilityKind.Channel, true, "Channels", ChannelLabels: [new ChannelLabel(1, "One"), new ChannelLabel(2, "Two")]) { Channels = [] }]);
        BridgeEndpointSet.Of(descriptor, A).Values.Select(e => e.Number).Should().BeEquivalentTo([1, 2]);
    }

    [Fact]
    public void The_device_type_picks_the_channel_capability_and_it_is_matched_exactly()
    {
        BridgeEndpointSet.Of(Typed(DeviceType.Outlet, Switch, true, (1, "a", true), (2, "b", true)), A).Values.Single().Number.Should().Be(0);
        BridgeEndpointSet.Of(Typed(DeviceType.Switch, "Switch.Channels", true, (1, "a", true)), A).Values.Single().Number.Should().Be(0);
    }

    [Fact]
    public void A_scene_controller_has_a_button_per_channel_or_one_button_and_buttons_are_never_commanded()
    {
        var buttons = BridgeEndpointSet.Of(Remote(1, 2, 3), A).Values;
        buttons.Should().HaveCount(3).And.OnlyContain(e => e.Kind == BridgeEndpointKind.Button && e.Controllable == null);
        BridgeEndpointSet.Of(Bare(DeviceType.SceneController), A).Values.Should().ContainSingle().Which.Number.Should().Be(0);
    }

    [Fact]
    public void A_gang_number_declared_twice_is_one_endpoint_and_the_first_declaration_wins()
    {
        var descriptor = Gangs(true, (1, "a", true), (1, "b", false));
        BridgeEndpointSet.Of(descriptor, A).Values.Should().ContainSingle().Which.Controllable.Should().BeTrue();
    }

    [Fact]
    public void A_dropped_gang_is_removed_and_alerts()
    {
        var result = Run(Sw(1, 2), Sw(1));
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_new_gang_is_added_and_does_not_alert()
    {
        var result = Run(Sw(1), Sw(1, 3));
        result.Entries.Should().Equal(Entry(ExposureChange.Added, 3));
        result.WarrantsAlert.Should().BeFalse();
    }

    [Fact]
    public void A_gang_that_moved_is_reidentified_under_its_new_number_and_neither_removed_nor_added()
    {
        var result = Run(Gangs(true, (1, "a", true)), Gangs(true, (4, "a", true)));
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1, next: 4));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void Gangs_that_swapped_numbers_are_both_reidentified()
    {
        var result = Run(Gangs(true, (1, "a", true), (2, "b", true)), Gangs(true, (1, "b", true), (2, "a", true)));
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1, next: 2), Entry(ExposureChange.ReIdentified, 2, next: 1));
    }

    [Fact]
    public void A_gang_that_moved_onto_the_number_of_a_dropped_one_reads_as_moved_and_the_old_one_removed()
    {
        var result = Run(Gangs(true, (1, "a", true), (2, "b", true)), Gangs(true, (2, "a", true)));
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1, next: 2), Entry(ExposureChange.Removed, 2));
    }

    [Fact]
    public void A_gang_whose_hardware_identity_changed_is_reidentified_in_place()
    {
        var result = Run(Gangs(true, (1, "a", true)), Gangs(true, (1, "b", true)));
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_gang_that_has_no_identity_before_and_gains_one_is_not_reidentified()
    {
        Run(Gangs(true, (1, null, true)), Gangs(true, (1, "a", true))).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void Several_changes_give_one_entry_each_and_the_alert_follows_the_worst()
    {
        var result = Run(Sw(1, 2), Sw(1, 5));
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, 2), Entry(ExposureChange.Added, 5));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void The_entries_do_not_depend_on_the_order_the_gangs_are_declared_in()
    {
        Run(Sw(3, 1, 2), Sw(6, 5, 4)).Entries.Should().Equal(Entry(ExposureChange.Removed, 1), Entry(ExposureChange.Removed, 2),
            Entry(ExposureChange.Removed, 3), Entry(ExposureChange.Added, 4), Entry(ExposureChange.Added, 5), Entry(ExposureChange.Added, 6));
    }

    [Fact]
    public void Scene_controller_buttons_change_membership_but_never_controllability()
    {
        Run(Remote(1, 2), Remote(1)).Entries.Should().Equal(Entry(ExposureChange.Removed, 2, Buttons));
        var flipped = Typed(DeviceType.SceneController, Buttons, false, (1, "id1", false), (2, "id2", false));
        Run(Remote(1, 2), flipped).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void Outlet_gangs_are_annotated_like_switch_gangs()
    {
        var before = Typed(DeviceType.Outlet, Outlet, true, (1, "a", true), (2, "b", true));
        var after = Typed(DeviceType.Outlet, Outlet, true, (1, "a", true));
        Run(before, after).Entries.Should().Equal(Entry(ExposureChange.Removed, 2, Outlet));
    }

    [Fact]
    public void A_gang_that_lost_control_is_read_only_and_alerts()
    {
        var result = Run(Gangs(true, (1, "a", true), (2, "b", true)), Gangs(true, (1, "a", true), (2, "b", false)));
        result.Entries.Should().Equal(Entry(ExposureChange.ReadOnly, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_gang_that_regained_control_is_controllable_again_and_does_not_alert()
    {
        var result = Run(Gangs(true, (1, "a", false)), Gangs(true, (1, "a", true)));
        result.Entries.Should().Equal(Entry(ExposureChange.ControllableAgain, 1));
        result.WarrantsAlert.Should().BeFalse();
    }

    [Fact]
    public void A_capability_that_lost_control_makes_every_gang_read_only_whatever_the_gangs_say()
    {
        var result = Run(Gangs(true, (1, "a", true), (2, "b", true)), Gangs(false, (1, "a", true), (2, "b", true)));
        result.Entries.Should().Equal(Entry(ExposureChange.ReadOnly, 1), Entry(ExposureChange.ReadOnly, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_capability_that_regained_control_frees_only_the_gangs_that_are_commandable_now()
    {
        var result = Run(Gangs(false, (1, "a", true), (2, "b", true)), Gangs(true, (1, "a", true), (2, "b", false)));
        result.Entries.Should().Equal(Entry(ExposureChange.ControllableAgain, 1));
        result.WarrantsAlert.Should().BeFalse();
    }

    [Fact]
    public void A_gang_that_lost_control_while_the_capability_was_read_only_changes_nothing()
    {
        Run(Gangs(false, (1, "a", true)), Gangs(false, (1, "a", false))).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_moved_gang_that_lost_control_is_read_only_under_its_new_number()
    {
        var result = Run(Gangs(true, (1, "a", true)), Gangs(true, (4, "a", false)));
        result.Entries.Should().BeEquivalentTo([Entry(ExposureChange.ReIdentified, 1, next: 4), Entry(ExposureChange.ReadOnly, 4)]);
    }

    [Fact]
    public void Only_the_channel_capability_of_the_device_type_is_read()
    {
        var before = new CapabilityAvailabilityDescriptor(DeviceType.Switch, [..Sw(1).Capabilities, Typed(DeviceType.Outlet, Outlet, true, (7, "x", true)).Capabilities[0]]);
        var after = new CapabilityAvailabilityDescriptor(DeviceType.Switch, [..Gangs(true, (1, "id1", false)).Capabilities, Typed(DeviceType.Outlet, Outlet, true, (7, "x", false)).Capabilities[0]]);
        Run(before, after).Entries.Should().Equal(Entry(ExposureChange.ReadOnly, 1));
    }

    [Fact]
    public void Channels_that_appear_on_a_switch_without_any_replace_the_default_endpoint_and_alert()
    {
        var result = Run(Bare(DeviceType.Switch), Sw(1, 2));
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, 0), Entry(ExposureChange.Added, 1), Entry(ExposureChange.Added, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void Channels_that_appear_on_an_outlet_or_a_scene_controller_without_any_replace_the_default_endpoint()
    {
        Run(Bare(DeviceType.Outlet), Typed(DeviceType.Outlet, Outlet, true, (1, "a", true))).Entries
            .Should().Equal(Entry(ExposureChange.Removed, 0, Outlet), Entry(ExposureChange.Added, 1, Outlet));
        var result = Run(Bare(DeviceType.SceneController), Remote(1, 2));
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, 0, Buttons), Entry(ExposureChange.Added, 1, Buttons), Entry(ExposureChange.Added, 2, Buttons));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void Channels_that_vanish_from_a_switch_leave_the_default_endpoint_in_place()
    {
        var result = Run(Sw(1, 2), Bare(DeviceType.Switch));
        result.Entries.Should().Equal(Entry(ExposureChange.Added, 0), Entry(ExposureChange.Removed, 1), Entry(ExposureChange.Removed, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_channel_zero_that_vanishes_with_every_other_channel_stays_as_the_default_endpoint()
    {
        var result = Run(Sw(0, 1), Bare(DeviceType.Switch));
        result.Entries.Should().Equal(Entry(ExposureChange.ReadOnly, 0), Entry(ExposureChange.Removed, 1));
        Run(Gangs(true, (0, "a", false)), Bare(DeviceType.Switch)).Should().Be(ExposureAnnotation.Empty);
        Run(Remote(0), Bare(DeviceType.SceneController)).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_channel_zero_that_replaces_the_default_endpoint_is_the_same_endpoint()
    {
        Run(Bare(DeviceType.Switch), Sw(0)).Entries.Should().Equal(Entry(ExposureChange.ControllableAgain, 0));
    }

    [Fact]
    public void A_change_that_leaves_the_endpoints_alone_annotates_nothing()
    {
        var before = Typed(DeviceType.Switch, Switch, true, (1, "a", true));
        var after = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [before.Capabilities[0] with { Label = "Renamed", IsCritical = true }, new CapabilityAvailability("switch.indicatorMode", CapabilityKind.Enum, true, "Indicator", ["on", "off"])]);
        Run(before, after).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_device_with_one_endpoint_that_keeps_its_id_annotates_nothing()
    {
        var dimmable = new CapabilityAvailabilityDescriptor(DeviceType.Light, [OnOff, new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Level")]);
        Run(Lamp(), dimmable).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_light_that_gains_on_off_is_added_and_one_that_loses_it_is_removed()
    {
        Run(Bare(DeviceType.Light), Lamp()).Entries.Should().Equal(Entry(ExposureChange.Added, null, null));
        var result = Run(Lamp(), Bare(DeviceType.Light));
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, null, null));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void Channels_of_a_type_the_bridge_does_not_fan_out_annotate_nothing()
    {
        Run(Typed(DeviceType.Sensor, "sensor.channels", true, (1, "a", true)), Typed(DeviceType.Sensor, "sensor.channels", true, (1, "a", true), (2, "b", true))).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_device_that_was_unclassified_was_never_exposed_so_its_first_type_only_adds()
    {
        foreach (var before in new[] { Bare(DeviceType.Unknown), null })
        {
            var result = Run(before, Sw(1), oldType: DeviceType.Unknown);
            result.Entries.Should().Equal(Entry(ExposureChange.Added, 1));
            result.WarrantsAlert.Should().BeFalse();
        }
    }

    [Fact]
    public void A_typed_source_with_no_descriptor_was_exposed_with_the_default_endpoint_its_channels_replace()
    {
        var result = Run(null, Sw(1, 2), oldType: DeviceType.Switch);
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, 0), Entry(ExposureChange.Added, 1), Entry(ExposureChange.Added, 2));
        result.WarrantsAlert.Should().BeTrue();
        Run(null, Remote(1), oldType: DeviceType.SceneController).Entries
            .Should().Equal(Entry(ExposureChange.Removed, 0, Buttons), Entry(ExposureChange.Added, 1, Buttons));
    }

    [Fact]
    public void An_active_unclassified_source_on_a_typed_device_is_read_as_the_device_type()
    {
        var result = Run(Bare(DeviceType.Unknown), Sw(1, 2), oldType: DeviceType.Switch);
        result.Entries.Should().Equal(Entry(ExposureChange.Removed, 0), Entry(ExposureChange.Added, 1), Entry(ExposureChange.Added, 2));
        result.WarrantsAlert.Should().BeTrue();
        Run(Sw(1, 2), Bare(DeviceType.Unknown), oldType: DeviceType.Switch).Entries
            .Should().Equal(Entry(ExposureChange.Added, 0), Entry(ExposureChange.Removed, 1), Entry(ExposureChange.Removed, 2));
    }

    [Fact]
    public void A_new_descriptor_is_required()
    {
        var act = () => ExposureAnnotator.Annotate(Sw(1), null!, DeviceType.Switch, A, A, ModelChangePathKind.Structural, true, true);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Not_exposed_annotates_nothing()
    {
        Run(Sw(1, 2), Sw(1), exposed: false).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_source_that_is_not_active_annotates_nothing()
    {
        Run(Sw(1, 2), Sw(1), active: false).Should().Be(ExposureAnnotation.Empty);
    }

    [Theory]
    [InlineData(ModelChangePathKind.Passthrough)]
    [InlineData(ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangePathKind.PersistOnly)]
    public void A_change_that_records_no_model_event_annotates_nothing(ModelChangePathKind path)
    {
        Run(Sw(1, 2), Sw(1), path: path).Should().Be(ExposureAnnotation.Empty);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_rehome_of_a_device_that_is_not_exposed_or_not_active_annotates_nothing(bool exposed, bool active)
    {
        Run(Sw(1), Sw(1), A, B, exposed: exposed, active: active).Should().Be(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_rehome_of_a_source_whose_descriptor_did_not_change_re_identifies_every_endpoint()
    {
        var result = Run(Sw(1, 2), Sw(1, 2), A, B);
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1), Entry(ExposureChange.ReIdentified, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_rehome_into_a_type_without_fan_out_re_identifies_every_old_endpoint_and_adds_the_single_one()
    {
        var result = Run(Sw(1, 2), Lamp(), A, B);
        result.Entries.Should().Equal(Entry(ExposureChange.Added, null, null), Entry(ExposureChange.ReIdentified, 1), Entry(ExposureChange.ReIdentified, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_rehome_of_a_single_endpoint_device_re_identifies_that_endpoint()
    {
        var result = Run(Lamp(), Lamp(), A, B);
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, null, null));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_rehome_from_a_single_endpoint_to_a_gang_device_adds_endpoint_zero_as_a_new_endpoint()
    {
        Run(Lamp(), Bare(DeviceType.Switch), A, B).Entries
            .Should().Equal(Entry(ExposureChange.ReIdentified, null, null), Entry(ExposureChange.Added, 0));
    }

    [Fact]
    public void A_rehome_of_a_device_with_the_default_endpoint_re_identifies_endpoint_zero()
    {
        Run(Bare(DeviceType.Switch), Bare(DeviceType.Switch), A, B).Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 0));
    }

    [Fact]
    public void A_rehome_between_gang_types_re_identifies_the_old_gangs_and_adds_only_the_slots_it_lacks()
    {
        var outlet = Typed(DeviceType.Outlet, Outlet, true, (1, "id1", true), (2, "id2", true), (3, "id3", true));
        Run(Sw(1, 2), outlet, A, B).Entries.Should().Equal(Entry(ExposureChange.Added, 3, Outlet),
            Entry(ExposureChange.ReIdentified, 1), Entry(ExposureChange.ReIdentified, 2));
    }

    [Fact]
    public void A_rehome_ignores_what_the_old_descriptor_has_in_common_with_the_new_one()
    {
        Run(Sw(1, 2), Sw(2, 3), A, B).Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1), Entry(ExposureChange.ReIdentified, 2), Entry(ExposureChange.Added, 3));
    }

    [Fact]
    public void A_rehome_of_a_typed_source_with_no_old_descriptor_re_identifies_the_default_endpoint()
    {
        var result = Run(null, Sw(1, 2), A, B, oldType: DeviceType.Switch);
        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 0), Entry(ExposureChange.Added, 1), Entry(ExposureChange.Added, 2));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_rehome_reads_the_old_endpoints_by_the_device_type_not_the_source_descriptor()
    {
        Run(Bare(DeviceType.Unknown), Sw(1), A, B, oldType: DeviceType.Switch).Entries
            .Should().Equal(Entry(ExposureChange.ReIdentified, 0), Entry(ExposureChange.Added, 1));
    }

    [Fact]
    public void A_collapse_re_identifies_every_endpoint_the_new_device_has_and_warrants_the_alert()
    {
        var result = ExposureAnnotator.ForCollapse(Typed(DeviceType.Outlet, Outlet, true, (1, "a", true), (2, "b", true)), A);

        result.Entries.Should().Equal(Entry(ExposureChange.ReIdentified, 1, Outlet), Entry(ExposureChange.ReIdentified, 2, Outlet));
        result.WarrantsAlert.Should().BeTrue();
    }

    [Fact]
    public void A_collapse_into_a_device_the_bridge_builds_nothing_for_has_nothing_to_report()
    {
        ExposureAnnotator.ForCollapse(Bare(DeviceType.Unknown), A).Should().BeSameAs(ExposureAnnotation.Empty);
    }

    [Fact]
    public void A_retired_device_with_mapped_channels_re_identifies_them_under_their_new_numbers_and_one_without_is_removed_whole()
    {
        ExposureAnnotator.ForCollapsedAway(Outlet, [new CollapseChannelMapping(null, 1), new CollapseChannelMapping(3, 2)])
            .Should().Equal(Entry(ExposureChange.ReIdentified, null, Outlet, 1), Entry(ExposureChange.ReIdentified, 3, Outlet, 2));
        ExposureAnnotator.ForCollapsedAway(Outlet, []).Should().Equal(Entry(ExposureChange.Removed, null, null));
    }
}
