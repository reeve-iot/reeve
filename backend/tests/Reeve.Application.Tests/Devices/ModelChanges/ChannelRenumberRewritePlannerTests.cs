using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class ChannelRenumberRewritePlannerTests
{
    private const string Switch = "switch.channels";

    private static CapabilityAvailabilityDescriptor Descriptor(string key, params (int Number, bool Controllable)[] channels)
        => new(DeviceType.Switch,
        [
            new CapabilityAvailability(key, CapabilityKind.Channel, true, "Channels")
            {
                Channels = channels.Select(c => new ChannelDeclaration(c.Number, null, $"Ch {c.Number}", c.Controllable)).ToArray(),
            },
        ]);

    private static CapabilityAvailabilityDescriptor Declares(params int[] numbers)
        => Descriptor(Switch, numbers.Select(n => (n, true)).ToArray());

    private static IReadOnlyDictionary<ChannelRenumberKey, int?> Map(params (int Old, int? New)[] entries)
        => entries.ToDictionary(e => new ChannelRenumberKey(Switch, e.Old), e => e.New);

    private static DeviceReference State(int number, string member = "isOn", string id = "r")
        => new("automation", Guid.NewGuid(), id, Guid.Empty, CanonicalPropertyKey.Format("switch", number, member), null, null,
            DeviceReferenceKind.StateRead);

    private static DeviceReference Write(int number)
        => new("scene", Guid.NewGuid(), "w", Guid.Empty, CanonicalPropertyKey.Format("switch", number, "isOn"), null, null,
            DeviceReferenceKind.Write);

    private static DeviceReference Label(int number)
        => new("channel-label", Guid.NewGuid(), "l", Guid.Empty, Switch, number, null, DeviceReferenceKind.ChannelLabel);

    private static DeviceReference Button(int index)
        => new("automation", Guid.NewGuid(), "b", Guid.Empty, null, null, index, DeviceReferenceKind.ButtonEvent);

    private static IReadOnlyList<ChannelReferenceRewrite> Plan(IReadOnlyDictionary<ChannelRenumberKey, int?> map,
        IReadOnlyList<CapabilityAvailabilityDescriptor?> sources, params DeviceReference[] references)
        => ChannelRenumberRewritePlanner.Plan(Guid.Empty, map, sources, references);

    private static CapabilityAvailabilityDescriptor Realistic(params int[] numbers)
        => new(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.isOn", CapabilityKind.Toggle, true, "Power"),
            new CapabilityAvailability("energy.power", CapabilityKind.Number, false, "Power"),
            new CapabilityAvailability(Switch, CapabilityKind.Channel, true, "Channels")
            {
                Channels = numbers.Select(n => new ChannelDeclaration(n, null, $"Ch {n}")).ToArray(),
            },
        ]);

    [Fact]
    public void Single_move_rewrites_the_reference_to_the_new_number_and_key()
    {
        var reference = State(3);

        var plan = Plan(Map((3, 4)), [Declares(1, 2, 4)], reference);

        plan.Should().ContainSingle().Which.Should().Be(
            new ChannelReferenceRewrite(reference, 3, 4, "switch.channels[4].isOn"));
    }

    [Fact]
    public void Reference_at_an_unmoved_number_is_left_alone()
    {
        Plan(Map((3, 4)), [Declares(1, 4)], State(1)).Should().BeEmpty();
    }

    [Fact]
    public void Swap_rewrites_nothing_because_both_numbers_are_still_declared()
    {
        Plan(Map((1, 2), (2, 1)), [Declares(1, 2)], State(1), State(2), Write(1), Label(2)).Should().BeEmpty();
    }

    [Fact]
    public void Chain_rewrites_the_vacated_number_only()
    {
        var atOne = State(1);
        var atTwo = State(2);

        var plan = Plan(Map((1, 2), (2, 3)), [Declares(2, 3)], atOne, atTwo);

        plan.Should().ContainSingle().Which.Reference.Should().BeSameAs(atOne);
        plan[0].NewNumber.Should().Be(2);
    }

    [Fact]
    public void Chain_is_not_followed_transitively()
    {
        Plan(Map((1, 2), (2, 3)), [Declares(2, 3)], State(1)).Single().NewNumber.Should().Be(2);
    }

    [Fact]
    public void Another_source_still_declaring_the_old_number_keeps_the_reference()
    {
        Plan(Map((3, 4)), [Declares(4), Declares(3, 5)], State(3), Label(3)).Should().BeEmpty();
    }

    [Fact]
    public void Another_source_declaring_the_new_number_is_enough()
    {
        Plan(Map((3, 4)), [Declares(1), Declares(4)], State(3)).Should().ContainSingle();
    }

    [Fact]
    public void New_number_that_no_source_declares_rewrites_nothing()
    {
        Plan(Map((3, 4)), [Declares(1, 2), null], State(3)).Should().BeEmpty();
    }

    [Fact]
    public void Undescribed_source_declares_nothing()
    {
        Plan(Map((3, 4)), [null, Declares(4)], State(3)).Should().ContainSingle();
    }

    [Fact]
    public void Write_reference_is_rewritten_even_when_the_new_channel_is_read_only()
    {
        var write = Write(3);

        var plan = Plan(Map((3, 4)), [Descriptor(Switch, (4, false))], write);

        plan.Should().ContainSingle().Which.NewCapabilityKey.Should().Be("switch.channels[4].isOn");
    }

    [Fact]
    public void Identity_changed_entry_rewrites_nothing()
    {
        Plan(Map((3, null)), [Declares(3)], State(3)).Should().BeEmpty();
        Plan(Map((3, null)), [Declares(1)], State(3), Label(3)).Should().BeEmpty();
    }

    [Fact]
    public void Button_index_reference_is_rewritten_on_a_scene_controller()
    {
        var map = new Dictionary<ChannelRenumberKey, int?> { [new("scenecontroller.channels", 1)] = 2 };
        var button = Button(1);

        var plan = Plan(map, [Descriptor("scenecontroller.channels", (2, true))], button);

        plan.Should().ContainSingle().Which.Should().Be(new ChannelReferenceRewrite(button, 1, 2, null));
    }

    [Fact]
    public void Button_index_is_kept_when_the_device_has_no_scene_controller_channel_at_the_new_number()
    {
        var map = new Dictionary<ChannelRenumberKey, int?> { [new("scenecontroller.channels", 1)] = 2 };

        Plan(map, [Declares(2)], Button(1)).Should().BeEmpty();
    }

    [Fact]
    public void Channel_label_reference_keeps_its_capability_key()
    {
        var label = Label(3);

        var plan = Plan(Map((3, 4)), [Declares(4)], label);

        plan.Should().ContainSingle().Which.Should().Be(new ChannelReferenceRewrite(label, 3, 4, null));
    }

    [Fact]
    public void Entry_for_another_capability_does_not_touch_a_reference_with_the_same_number()
    {
        var map = new Dictionary<ChannelRenumberKey, int?> { [new("dimmer.channels", 3)] = 4 };

        Plan(map, [Declares(4)], State(3)).Should().BeEmpty();
    }

    [Fact]
    public void A_reference_whose_key_differs_in_case_from_the_declared_one_is_not_rewritten()
    {
        var reference = new DeviceReference("scene", Guid.NewGuid(), "w", Guid.Empty, "Switch.channels[3].isOn", null, null,
            DeviceReferenceKind.Write);

        Plan(Map((3, 4)), [Descriptor("Switch.channels", (4, true))], reference).Should().BeEmpty();
    }

    [Fact]
    public void A_descriptor_key_differing_in_case_from_the_map_key_does_not_declare_the_new_number()
    {
        var reference = new DeviceReference("scene", Guid.NewGuid(), "w", Guid.Empty, "switch.channels[3].isOn", null, null,
            DeviceReferenceKind.Write);

        Plan(Map((3, 4)), [Descriptor("SWITCH.channels", (4, true))], reference).Should().BeEmpty();
        Plan(Map((3, 4)), [Descriptor("switch.channels", (4, true))], reference).Should().ContainSingle();
    }

    [Fact]
    public void Reference_without_a_channel_number_is_ignored()
    {
        var capabilityLevel = new DeviceReference("scene", Guid.NewGuid(), "w", Guid.Empty, "switch.isOn", null, null,
            DeviceReferenceKind.Write);

        Plan(Map((3, 4)), [Declares(4)], capabilityLevel).Should().BeEmpty();
    }

    [Fact]
    public void Several_references_to_one_old_number_are_all_rewritten()
    {
        Plan(Map((3, 4)), [Declares(4)], State(3), Write(3), Label(3)).Should().HaveCount(3);
    }

    [Fact]
    public void Empty_map_or_no_references_plan_nothing()
    {
        Plan(Map(), [Declares(1)], State(1)).Should().BeEmpty();
        Plan(Map((3, 4)), [Declares(4)]).Should().BeEmpty();
    }

    [Fact]
    public void Move_to_a_non_adjacent_number_targets_that_number()
    {
        var plan = Plan(Map((3, 7)), [Declares(1, 7)], State(3));

        plan.Should().ContainSingle().Which.Should().Match<ChannelReferenceRewrite>(
            r => r.NewNumber == 7 && r.NewCapabilityKey == "switch.channels[7].isOn");
    }

    [Fact]
    public void Skipped_references_do_not_stop_the_rewrites_after_them()
    {
        var unmapped = State(9);
        var stillDeclared = State(5);
        var identityChanged = State(8);
        var moved = State(3);

        var plan = Plan(Map((5, 6), (8, null), (3, 4)), [Declares(5, 6, 4, 9)], unmapped, stillDeclared, identityChanged, moved);

        plan.Should().ContainSingle().Which.Reference.Should().BeSameAs(moved);
    }

    [Fact]
    public void Identity_changed_entry_is_not_treated_as_a_move_to_channel_zero()
    {
        Plan(Map((3, null)), [Declares(0, 1)], State(3), Write(3), Label(3)).Should().BeEmpty();
    }

    [Fact]
    public void Descriptor_with_other_capabilities_still_declares_its_channels()
    {
        Plan(Map((3, 4)), [Realistic(1, 3)], State(3)).Should().BeEmpty();
        Plan(Map((3, 4)), [Realistic(1, 4)], State(3)).Should().ContainSingle();
    }

    [Fact]
    public void Capability_of_another_kind_under_the_channel_key_declares_nothing()
    {
        var notAChannelList = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new CapabilityAvailability(Switch, CapabilityKind.Toggle, true, "Not channels")
            {
                Channels = [new ChannelDeclaration(3, null, "Ch 3")],
            },
        ]);

        Plan(Map((3, 4)), [Declares(4), notAChannelList], State(3)).Should().ContainSingle();
        Plan(Map((3, 4)), [notAChannelList], State(3)).Should().BeEmpty();
    }

    [Fact]
    public void Key_that_names_a_different_number_than_the_reference_keeps_its_key()
    {
        var odd = new DeviceReference("scene", Guid.NewGuid(), "w", Guid.Empty, "switch.channels[9].isOn", 3, null,
            DeviceReferenceKind.Write);

        var plan = Plan(Map((3, 4)), [Declares(4)], odd);

        plan.Should().ContainSingle().Which.NewCapabilityKey.Should().BeNull();
    }

    [Fact]
    public void Chain_keeps_the_label_at_the_target_so_the_label_index_stays_unique()
    {
        var plan = Plan(Map((1, 2), (2, 3)), [Declares(2, 3)], Label(1), Label(2));

        plan.Should().BeEmpty();
    }

    [Fact]
    public void Chain_drops_only_the_colliding_label_move_and_still_rewrites_critical_references()
    {
        var trigger = State(1);
        var action = Write(1);

        var plan = Plan(Map((1, 2), (2, 3)), [Declares(2, 3)], Label(1), trigger, Label(2), action);

        plan.Select(r => r.Reference).Should().BeEquivalentTo([trigger, action], o => o.WithStrictOrdering());
    }

    [Fact]
    public void Label_moves_when_no_label_sits_at_the_target()
    {
        Plan(Map((1, 2), (2, 3)), [Declares(2, 3)], Label(1), Label(9)).Should().ContainSingle();
    }

    [Fact]
    public void Label_at_the_target_on_another_capability_does_not_block_the_move()
    {
        var other = new DeviceReference("channel-label", Guid.NewGuid(), "l", Guid.Empty, "dimmer.channels", 4, null,
            DeviceReferenceKind.ChannelLabel);

        Plan(Map((3, 4)), [Declares(4)], Label(3), other).Should().ContainSingle();
    }

    [Fact]
    public void References_of_another_device_are_never_rewritten()
    {
        var device = Guid.NewGuid();
        var mine = new DeviceReference("scene", Guid.NewGuid(), "w", device, "switch.channels[3].isOn", null, null,
            DeviceReferenceKind.Write);
        var theirs = mine with { DeviceId = Guid.NewGuid(), ObjectId = Guid.NewGuid() };

        var plan = ChannelRenumberRewritePlanner.Plan(device, Map((3, 4)), [Declares(4)], [theirs, mine]);

        plan.Should().ContainSingle().Which.Reference.Should().BeSameAs(mine);
    }

    [Fact]
    public void Two_old_numbers_mapped_to_one_new_number_rewrite_nothing()
    {
        Plan(Map((1, 3), (2, 3)), [Declares(3)], State(1), State(2)).Should().BeEmpty();
    }

    [Fact]
    public void Shared_target_on_another_capability_is_not_ambiguous()
    {
        var map = new Dictionary<ChannelRenumberKey, int?>
        {
            [new(Switch, 1)] = 3,
            [new("dimmer.channels", 2)] = 3,
        };
        var dimmer = new DeviceReference("scene", Guid.NewGuid(), "w", Guid.Empty, "dimmer.channels[2].isOn", null, null,
            DeviceReferenceKind.Write);

        Plan(map, [Declares(3), Descriptor("dimmer.channels", (3, true))], State(1), dimmer).Should().HaveCount(2);
    }

    [Fact]
    public void Duplicate_references_each_get_a_row()
    {
        var reference = State(3);

        Plan(Map((3, 4)), [Declares(4)], reference, reference).Should().HaveCount(2);
    }

    [Fact]
    public void Only_a_label_blocks_a_label_move_not_a_trigger_or_a_label_of_another_device()
    {
        var elsewhere = Label(2) with { DeviceId = Guid.NewGuid(), ObjectId = Guid.NewGuid() };
        var moved = Label(1);

        var plan = Plan(Map((1, 2), (2, 3)), [Declares(2, 3)], moved, State(2), Write(2), elsewhere);

        plan.Should().ContainSingle().Which.Reference.Should().BeSameAs(moved);
    }
}
