using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Application.Tests.Devices.ModelFindings;

public sealed class DeviceTargetResolverTests
{
    private static readonly Guid DeviceId = Guid.NewGuid();

    [Fact]
    public void Any_source_with_capability_resolves_reference()
    {
        var descriptors = new CapabilityAvailabilityDescriptor?[]
        {
            null,
            Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")),
        };

        var result = ResolveDescriptors(descriptors, Reference("light.isOn"), RevalidationMode.Structural);

        result.Should().BeNull();
    }

    [Fact]
    public void A_whole_device_reference_has_no_capability_to_lose()
    {
        var reference = new DeviceReference("babymonitor", Guid.NewGuid(), "camera", DeviceId, null, null, null, DeviceReferenceKind.Device);

        ResolveDescriptors([], reference, RevalidationMode.Structural).Should().BeNull();
        ResolveDescriptors([null, Descriptor()], reference, RevalidationMode.Structural).Should().BeNull();
        ResolveDescriptors([Descriptor()], reference, RevalidationMode.Passthrough).Should().BeNull();
    }

    [Fact]
    public void Missing_reference_is_warning_when_a_source_has_no_descriptor()
    {
        var result = ResolveDescriptors(
            [null, Descriptor()], Reference("light.isOn"), RevalidationMode.Structural);

        result.Should().NotBeNull();
        result!.Code.Should().Be("device.capability.missing");
        result.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void Missing_reference_uses_reason_precedence_and_scan_mode_severity()
    {
        var lostControl = ResolveDescriptors(
            [Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, false, "On"))],
            Reference("light.isOn", isWrite: true), RevalidationMode.Structural);
        var passthroughMissing = ResolveDescriptors(
            [Descriptor()], Reference("light.isOn"), RevalidationMode.Passthrough);

        lostControl!.Code.Should().Be("device.capability.controllability-lost");
        lostControl.Severity.Should().Be(FindingSeverity.Error);
        passthroughMissing!.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void Capability_kind_change_is_distinguished_from_missing()
    {
        var result = ResolveDescriptors(
            [Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Number, true, "On"))],
            Reference("light.isOn"), RevalidationMode.Structural);

        result!.Code.Should().Be("device.capability.kind-changed");
    }

    [Fact]
    public void Capability_owned_by_another_type_is_missing()
    {
        var result = ResolveDescriptors([Descriptor()], Reference("sensor.motionDetected"), RevalidationMode.Structural);

        result!.Code.Should().Be("device.capability.missing");
    }

    [Fact]
    public void Channel_reference_requires_declared_channel_and_controllability_for_writes()
    {
        var capability = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(0, "a", "A", Controllable: false)],
        };
        var missing = ResolveDescriptors([Descriptor(capability)], Reference("switch.channels[1].isOn"), RevalidationMode.Structural);
        var notControllable = ResolveDescriptors([Descriptor(capability)], Reference("switch.channels[0].isOn", isWrite: true), RevalidationMode.Structural);

        missing!.Code.Should().Be("device.channel.missing");
        notControllable!.Code.Should().Be("device.capability.controllability-lost");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(null)]
    public void Unresolved_channel_in_recorded_renumber_map_uses_renumbered_finding(int? newNumber)
    {
        var result = ResolveDescriptors(
            [newNumber is null ? Descriptor() : Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(newNumber.Value, "stable", "Channel", true)],
            })],
            Reference("switch.channels[2].isOn"), RevalidationMode.Structural,
            new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = newNumber });

        result.Should().NotBeNull();
        result!.Code.Should().Be("device.channel.renumbered");
        result.Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public void Identity_change_at_same_number_that_is_no_longer_declared_is_reported_as_replaced()
    {
        var descriptor = Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels"));
        var reference = Reference("switch.channels[2].isOn") with { CapabilityKey = "switch.channels", ChannelNumber = 2 };
        ChannelRenumberKeys.For(reference).Should().Be(new ChannelRenumberKey("switch.channels", 2));
        var renumbered = new Dictionary<ChannelRenumberKey, int?> { [ChannelRenumberKeys.For(reference)] = null };

        var structural = ResolveDescriptors([descriptor], reference, RevalidationMode.Structural, renumbered);
        var passthrough = ResolveDescriptors([descriptor], reference, RevalidationMode.Passthrough, renumbered);

        structural!.Code.Should().Be("device.channel.renumbered");
        structural.Severity.Should().Be(FindingSeverity.Error);
        passthrough!.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void Identity_change_does_not_raise_when_channel_number_still_resolves()
    {
        var descriptor = Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "new-identity", "Channel", true)],
        });
        var reference = Reference("switch.channels[2].isOn") with { CapabilityKey = "switch.channels", ChannelNumber = 2 };

        ResolveDescriptors([descriptor], reference, RevalidationMode.Structural,
            new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = null }).Should().BeNull();
    }

    [Fact]
    public void Identity_change_does_not_override_another_source_that_resolves_channel()
    {
        var reference = Reference("switch.channels[2].isOn") with { CapabilityKey = "switch.channels", ChannelNumber = 2 };
        var resolves = Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "new-identity", "Channel", true)],
        });

        ResolveDescriptors([Descriptor(), resolves], reference, RevalidationMode.Structural,
            new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = null }).Should().BeNull();
    }

    [Fact]
    public void Identity_change_with_undescribed_source_keeps_missing_as_warning()
    {
        var reference = Reference("switch.channels[2].isOn") with { CapabilityKey = "switch.channels", ChannelNumber = 2 };
        var result = ResolveDescriptors([null, Descriptor()], reference, RevalidationMode.Structural,
            new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = null });

        result!.Code.Should().Be("device.channel.renumbered");
        result.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void Button_event_renumber_map_uses_scene_controller_key()
    {
        var reference = new DeviceReference("automation", Guid.NewGuid(), "button:2", DeviceId, null, null, 2, DeviceReferenceKind.ButtonEvent);
        var result = ResolveDescriptors([Descriptor(new CapabilityAvailability("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
        {
            Channels = [new ChannelDeclaration(3, "button-3", "Button 3", false)],
        })], reference, RevalidationMode.Structural,
            new Dictionary<ChannelRenumberKey, int?> { [new("scenecontroller.channels", 2)] = 5 });

        result!.Code.Should().Be("device.channel.renumbered");
    }

    [Fact]
    public void Renumber_map_does_not_replace_controllability_or_capability_missing_reasons()
    {
        var write = Reference("switch.channels[2].isOn", isWrite: true) with { CapabilityKey = "switch.channels", ChannelNumber = 2 };
        var map = new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = 5 };
        var lostControl = ResolveDescriptors([Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "same", "Channel", false)],
        })], write, RevalidationMode.Structural, map);
        var missing = ResolveDescriptors([Descriptor()], write, RevalidationMode.Structural, map);

        lostControl!.Code.Should().Be("device.capability.controllability-lost");
        missing!.Code.Should().Be("device.channel.renumbered");
    }

    [Fact]
    public void Controllability_loss_takes_precedence_over_a_renumber_map()
    {
        var descriptor = Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "same", "Channel", false)],
        });
        var result = ResolveDescriptors([descriptor], Reference("switch.channels[2].isOn", isWrite: true), RevalidationMode.Structural,
            new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = 5 });

        result!.Code.Should().Be("device.capability.controllability-lost");
    }

    [Fact]
    public void A_renumber_map_replaces_only_channel_missing_not_a_closer_reason_of_another_source()
    {
        var readOnly = Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "same", "Channel", false)],
        });
        var map = new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = 5 };
        var write = Reference("switch.channels[2].isOn", isWrite: true);

        ResolveDescriptors([Descriptor(), readOnly], write, RevalidationMode.Structural, map)!
            .Code.Should().Be("device.capability.controllability-lost");
        ResolveDescriptors([Descriptor(), Descriptor()], write, RevalidationMode.Structural, map)!
            .Code.Should().Be("device.channel.renumbered");
    }

    [Fact]
    public void A_renumber_map_does_not_apply_to_a_reference_whose_key_differs_only_in_case()
    {
        var map = new Dictionary<ChannelRenumberKey, int?> { [new("switch.channels", 2)] = 5 };
        var descriptor = Descriptor(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(5, "moved", "Moved", true)],
        });

        ResolveDescriptors([descriptor], Reference("SWITCH.channels[2].isOn", isWrite: true), RevalidationMode.Structural, map)!
            .Code.Should().Be("device.channel.missing");
        ResolveDescriptors([descriptor], Reference("switch.channels[2].isOn", isWrite: true), RevalidationMode.Structural, map)!
            .Code.Should().Be("device.channel.renumbered");
    }

    [Fact]
    public void Removed_channel_without_a_renumber_map_remains_missing()
    {
        var result = ResolveDescriptors([Descriptor()], Reference("switch.channels[2].isOn"),
            RevalidationMode.Structural, new Dictionary<ChannelRenumberKey, int?>());

        result!.Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void Renumber_map_for_another_capability_does_not_change_the_finding_code()
    {
        var result = ResolveDescriptors([Descriptor()], Reference("switch.channels[2].isOn"),
            RevalidationMode.Structural, new Dictionary<ChannelRenumberKey, int?>
            {
                [new ChannelRenumberKey("slider.channels", 2)] = 5,
            });

        result!.Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void Button_event_checks_only_scene_controller_channel_membership_without_controllability()
    {
        var declared = new CapabilityAvailability("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
        {
            Channels = [new ChannelDeclaration(2, "button", "Button", Controllable: false)],
        };
        var reference = new DeviceReference("automation", Guid.NewGuid(), "button:2", DeviceId,
            null, null, 2, DeviceReferenceKind.ButtonEvent);

        ResolveDescriptors([Descriptor(declared)], reference, RevalidationMode.Structural).Should().BeNull();
        ResolveDescriptors([Descriptor()], reference, RevalidationMode.Structural).Should().BeNull();
        var missing = ResolveDescriptors([Descriptor(declared)], reference with { ButtonIndex = 3 }, RevalidationMode.Structural);
        missing!.Code.Should().Be("device.channel.missing");
    }

    private static readonly DeviceReference ButtonTwo = new("automation", Guid.NewGuid(), "button:2", DeviceId,
        null, null, 2, DeviceReferenceKind.ButtonEvent);

    private static CapabilityAvailabilityDescriptor Remote(params CapabilityAvailability[] capabilities) =>
        new(DeviceType.SceneController, capabilities);

    private static CapabilityAvailability Buttons(int number) =>
        new("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
        {
            Channels = [new ChannelDeclaration(number, $"b{number}", $"Button {number}", Controllable: false)],
        };

    private static readonly CapabilityAvailability Battery = new("scenecontroller.batteryLevel", CapabilityKind.Number, false, "Battery");

    [Fact]
    public void A_remote_that_never_listed_its_buttons_raises_no_finding()
    {
        ResolveDescriptors([Remote(Battery)], ButtonTwo, RevalidationMode.Structural).Should().BeNull();
        ResolveDescriptors([Remote()], ButtonTwo, RevalidationMode.Structural).Should().BeNull();
    }

    [Fact]
    public void A_scene_controller_that_dropped_its_button_list_raises_channel_missing()
    {
        var result = ResolveDescriptors([Remote(Battery)], ButtonTwo, RevalidationMode.Structural, buttonListDropped: true);

        result!.Code.Should().Be("device.channel.missing");
        result.Severity.Should().Be(FindingSeverity.Error);
        ResolveDescriptors([Descriptor(), Remote()], ButtonTwo, RevalidationMode.Structural, buttonListDropped: true)!
            .Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void A_dropped_list_is_a_warning_while_a_source_has_no_descriptor()
    {
        ResolveDescriptors([null, Remote(Battery)], ButtonTwo, RevalidationMode.Structural, buttonListDropped: true)!
            .Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void A_dropped_list_that_another_source_still_declares_resolves_through_that_source()
    {
        ResolveDescriptors([Remote(), Remote(Buttons(2))], ButtonTwo, RevalidationMode.Structural, buttonListDropped: true)
            .Should().BeNull();
    }

    [Fact]
    public void A_re_added_list_clears_a_held_finding_for_a_declared_button_and_keeps_it_for_an_undeclared_one()
    {
        var back = Remote(Buttons(2));

        ResolveDescriptors([back], ButtonTwo, RevalidationMode.Structural, buttonListDropped: true).Should().BeNull();
        ResolveDescriptors([back], ButtonTwo with { ButtonIndex = 3 }, RevalidationMode.Structural, buttonListDropped: true)!
            .Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void A_dropped_list_leaves_references_of_other_kinds_alone()
    {
        var state = Reference("scenecontroller.batteryLevel");

        ResolveDescriptors([Remote(Battery)], state, RevalidationMode.Structural, buttonListDropped: true).Should().BeNull();
    }

    [Theory]
    [InlineData(DeviceType.Switch)]
    [InlineData(DeviceType.Outlet)]
    public void Button_event_does_not_treat_a_switch_or_outlet_channel_as_a_scene_controller(DeviceType type)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(type,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(2, "button", "Button", Controllable: true)],
            }]);
        var reference = new DeviceReference("automation", Guid.NewGuid(), "button:2", DeviceId,
            null, null, 2, DeviceReferenceKind.ButtonEvent);

        ResolveDescriptors([descriptor], reference, RevalidationMode.Structural).Should().BeNull();
    }

    [Fact]
    public void Button_trigger_on_a_scene_controller_that_declares_uncontrollable_channels_raises_no_finding()
    {
        var capability = new CapabilityAvailability("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
        {
            Channels = [new ChannelDeclaration(1, "b1", "Button 1", Controllable: false)],
        };
        var reference = new DeviceReference("automation", Guid.NewGuid(), "trigger:t:buttonIndex:1", DeviceId, null, null, 1, DeviceReferenceKind.ButtonEvent);

        var result = ResolveDescriptors([new CapabilityAvailabilityDescriptor(DeviceType.SceneController, [capability])],
            reference, RevalidationMode.Structural);

        result.Should().BeNull();
    }

    [Fact]
    public void State_trigger_on_a_read_only_sensor_raises_no_finding()
    {
        var capability = new CapabilityAvailability("sensor.motionDetected", CapabilityKind.Toggle, false, "Motion");
        var reference = new DeviceReference("automation", Guid.NewGuid(), "trigger:t:sensor.motionDetected", DeviceId,
            "sensor.motionDetected", null, null, DeviceReferenceKind.StateRead);

        var result = ResolveDescriptors([new CapabilityAvailabilityDescriptor(DeviceType.Sensor, [capability])],
            reference, RevalidationMode.Structural);

        result.Should().BeNull();
    }

    [Fact]
    public void A_write_to_a_channel_of_a_read_only_list_is_controllability_lost_whatever_the_channel_declares()
    {
        var noDeclaration = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, false, "Channels")
        {
            ChannelLabels = [new ChannelLabel(0, "Left")],
        };
        var channelSaysControllable = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, false, "Channels")
        {
            Channels = [new ChannelDeclaration(0, "a", "A", true)],
        };

        foreach (var list in new[] { noDeclaration, channelSaysControllable })
        {
            ResolveDescriptors([Descriptor(list)], Reference("switch.channels[0].isOn", isWrite: true), RevalidationMode.Structural)!
                .Code.Should().Be("device.capability.controllability-lost");
            ResolveDescriptors([Descriptor(list)], Reference("switch.channels[0].isOn"), RevalidationMode.Structural)
                .Should().BeNull("a read needs no controllability");
        }
    }

    [Fact]
    public void A_key_differing_only_in_case_is_not_the_declared_target()
    {
        var light = new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On");
        var channels = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(0, "a", "A", true)],
        };

        ResolveDescriptors([Descriptor(light)], Reference("LIGHT.ISON", isWrite: true), RevalidationMode.Structural)!
            .Code.Should().Be("device.capability.missing");
        ResolveDescriptors([Descriptor(channels)], Reference("SWITCH.channels[0].isOn", isWrite: true), RevalidationMode.Structural)!
            .Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void A_capability_that_changed_kind_and_is_read_only_reports_its_kind()
    {
        var result = ResolveDescriptors(
            [Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Number, false, "On"))],
            Reference("light.isOn", isWrite: true), RevalidationMode.Structural);

        result!.Code.Should().Be("device.capability.kind-changed");
    }

    [Fact]
    public void Passthrough_resolution_clears_and_unresolved_is_warning()
    {
        var result = ResolveDescriptors(
            [Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On"))],
            Reference("light.isOn"), RevalidationMode.Passthrough);

        result.Should().BeNull();
    }

    private const string? Fitting = null;

    private static CapabilityAvailability Brightness(double? min = null, double? max = null, string? unit = null) =>
        new("light.brightness", CapabilityKind.Number, true, "Brightness", Unit: unit, Min: min, Max: max);

    private static CapabilityAvailability Mode(params string[] tokens) =>
        new("climate.mode", CapabilityKind.Enum, true, "Mode", AllowedTokens: tokens.Length == 0 ? null : tokens);

    private static CapabilityAvailability Areas(params string[] tokens) =>
        new("vacuum.selectedAreas", CapabilityKind.TokenSet, true, "Areas", AllowedTokens: tokens.Length == 0 ? null : tokens);

    private static string? CodeOf(DeviceReference reference, params CapabilityAvailabilityDescriptor[] sources) =>
        ResolveDescriptors(sources, reference, RevalidationMode.Structural)?.Code;

    [Theory]
    [InlineData(-1d)]
    [InlineData(11d)]
    public void Stored_number_outside_the_instance_bounds_raises_value_domain_finding(double value)
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", value) };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 10))).Should().Be("device.capability.value-domain-changed");
    }

    [Theory]
    [InlineData(1d)]
    [InlineData(4d)]
    [InlineData(10d)]
    public void Stored_number_inside_or_on_the_bounds_resolves(double value)
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", value) };

        CodeOf(reference, Descriptor(Brightness(min: 1, max: 10))).Should().Be(Fitting);
    }

    [Fact]
    public void Stored_number_outside_the_catalogue_bounds_is_judged_when_the_instance_declares_none()
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", 150d) };

        CodeOf(reference, Descriptor(Brightness())).Should().Be("device.capability.value-domain-changed");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Non_finite_stored_number_is_not_a_domain_question(double value)
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", value) };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 10))).Should().Be(Fitting);
    }

    [Fact]
    public void Number_accepted_by_any_source_resolves()
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", 8d) };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 5)), Descriptor(Brightness(min: 0, max: 20))).Should().Be(Fitting);
    }

    [Fact]
    public void Absent_stored_value_is_not_judged()
    {
        CodeOf(Reference("light.brightness"), Descriptor(Brightness(min: 0, max: 5))).Should().Be(Fitting);
    }

    [Theory]
    [InlineData("heat", true)]
    [InlineData("cool", false)]
    [InlineData("bogus", false)]
    public void Stored_enum_token_is_judged_against_the_instance_and_the_catalogue(string token, bool resolves)
    {
        var reference = Reference("climate.mode") with { StoredValue = DeviceCommandValue.Enum("climate.mode", token) };

        CodeOf(reference, Descriptor(DeviceType.Climate, Mode("heat", "auto")))
            .Should().Be(resolves ? Fitting : "device.capability.value-domain-changed");
    }

    [Theory]
    [InlineData("cool", true)]
    [InlineData("bogus", false)]
    public void Enum_without_an_instance_token_list_is_judged_against_the_catalogue(string token, bool resolves)
    {
        var reference = Reference("climate.mode") with { StoredValue = DeviceCommandValue.Enum("climate.mode", token) };

        CodeOf(reference, Descriptor(DeviceType.Climate, Mode()))
            .Should().Be(resolves ? Fitting : "device.capability.value-domain-changed");
    }

    [Fact]
    public void Enum_token_accepted_by_another_source_resolves()
    {
        var reference = Reference("climate.mode") with { StoredValue = DeviceCommandValue.Enum("climate.mode", "cool") };

        CodeOf(reference, Descriptor(DeviceType.Climate, Mode("heat")), Descriptor(DeviceType.Climate, Mode("heat", "cool")))
            .Should().Be(Fitting);
    }

    [Fact]
    public void Tokenset_that_lost_a_member_raises_value_domain_finding()
    {
        var reference = Reference("vacuum.selectedAreas")
            with { StoredValue = DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["living", "bedroom"]) };

        CodeOf(reference, Descriptor(DeviceType.Vacuum, Areas("living", "kitchen"))).Should().Be("device.capability.value-domain-changed");
    }

    [Fact]
    public void Tokenset_still_accepted_by_another_source_resolves()
    {
        var reference = Reference("vacuum.selectedAreas")
            with { StoredValue = DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["living", "bedroom"]) };

        CodeOf(reference, Descriptor(DeviceType.Vacuum, Areas("living", "kitchen")),
            Descriptor(DeviceType.Vacuum, Areas("living", "bedroom"))).Should().Be(Fitting);
    }

    [Fact]
    public void Tokenset_is_not_judged_against_an_instance_without_a_token_list()
    {
        var reference = Reference("vacuum.selectedAreas")
            with { StoredValue = DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["living", "bedroom"]) };

        CodeOf(reference, Descriptor(DeviceType.Vacuum, Areas())).Should().Be(Fitting);
    }

    [Fact]
    public void Empty_tokenset_fits_any_token_list()
    {
        var reference = Reference("vacuum.selectedAreas")
            with { StoredValue = DeviceCommandValue.TokenSet("vacuum.selectedAreas", []) };

        CodeOf(reference, Descriptor(DeviceType.Vacuum, Areas("living"))).Should().Be(Fitting);
    }

    [Fact]
    public void Missing_capability_precedes_out_of_domain_value()
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", 11d) };

        CodeOf(reference, Descriptor()).Should().Be("device.capability.missing");
    }

    [Fact]
    public void Value_domain_of_one_source_wins_over_a_missing_capability_of_another()
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", 50d) };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 10)), Descriptor()).Should().Be("device.capability.value-domain-changed");
    }

    [Fact]
    public void Changed_kind_hides_the_value_of_the_same_source()
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", 150d) };
        var changedKind = new CapabilityAvailability("light.brightness", CapabilityKind.Toggle, true, "Brightness");

        CodeOf(reference, Descriptor(changedKind)).Should().Be("device.capability.kind-changed");
    }

    [Fact]
    public void Value_domain_of_one_source_wins_over_a_changed_kind_of_another()
    {
        var reference = Reference("light.brightness") with { StoredValue = DeviceCommandValue.Number("light.brightness", 50d) };
        var changedKind = new CapabilityAvailability("light.brightness", CapabilityKind.Toggle, true, "Brightness");

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 10)), Descriptor(changedKind))
            .Should().Be("device.capability.value-domain-changed");
    }

    [Fact]
    public void Write_to_a_read_only_capability_reports_controllability_lost_before_the_value()
    {
        var reference = Reference("light.brightness", isWrite: true)
            with { StoredValue = DeviceCommandValue.Number("light.brightness", 150d) };
        var readOnly = new CapabilityAvailability("light.brightness", CapabilityKind.Number, false, "Brightness", Min: 0, Max: 100);

        CodeOf(reference, Descriptor(readOnly)).Should().Be("device.capability.controllability-lost");
    }

    [Fact]
    public void Read_only_capability_of_one_source_wins_over_a_value_domain_of_another()
    {
        var reference = Reference("light.brightness", isWrite: true)
            with { StoredValue = DeviceCommandValue.Number("light.brightness", 50d) };
        var readOnly = new CapabilityAvailability("light.brightness", CapabilityKind.Number, false, "Brightness", Min: 0, Max: 100);

        CodeOf(reference, Descriptor(readOnly), Descriptor(Brightness(min: 0, max: 10)))
            .Should().Be("device.capability.controllability-lost");
    }

    [Fact]
    public void Typed_stored_value_is_judged_in_place_of_the_stored_text()
    {
        var reference = Reference("light.brightness") with
        {
            StoredValue = DeviceCommandValue.Number("light.brightness", 50d),
            StoredText = "150",
        };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 100))).Should().Be(Fitting);
        CodeOf(reference with { StoredValue = DeviceCommandValue.Number("light.brightness", 150d), StoredText = "50" },
            Descriptor(Brightness(min: 0, max: 100))).Should().Be("device.capability.value-domain-changed");
    }

    [Theory]
    [InlineData("gt")]
    [InlineData("gte")]
    [InlineData("lt")]
    [InlineData("lte")]
    [InlineData(" GT ")]
    public void Ordering_operand_is_a_threshold_and_is_not_judged_on_membership(string comparisonOperator)
    {
        var reference = Reference("light.brightness") with
        {
            StoredValue = DeviceCommandValue.Number("light.brightness", 150d),
            ComparisonOperator = comparisonOperator,
        };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 100))).Should().Be(Fitting);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("eq")]
    public void Equality_operand_is_judged_on_membership(string? comparisonOperator)
    {
        var reference = Reference("light.brightness") with
        {
            StoredValue = DeviceCommandValue.Number("light.brightness", 150d),
            ComparisonOperator = comparisonOperator,
        };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 100))).Should().Be("device.capability.value-domain-changed");
    }

    [Theory]
    [InlineData("150", "device.capability.value-domain-changed")]
    [InlineData("1.5e2", "device.capability.value-domain-changed")]
    [InlineData("50", Fitting)]
    [InlineData("not a number", Fitting)]
    [InlineData("", Fitting)]
    public void Trigger_text_is_parsedAs_the_declared_number_before_it_is_judged(string text, string? expected)
    {
        var reference = Reference("light.brightness") with { StoredText = text };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 100))).Should().Be(expected);
    }

    [Theory]
    [InlineData("heat", Fitting)]
    [InlineData("bogus", "device.capability.value-domain-changed")]
    public void Trigger_text_is_taken_as_the_token_of_an_enum(string text, string? expected)
    {
        var reference = Reference("climate.mode") with { StoredText = text };

        CodeOf(reference, Descriptor(DeviceType.Climate, Mode("heat", "auto"))).Should().Be(expected);
    }

    [Fact]
    public void Trigger_text_of_a_capability_that_takes_neither_number_nor_token_is_not_judged()
    {
        var reference = Reference("light.isOn") with { StoredText = "true" };

        CodeOf(reference, Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On"))).Should().Be(Fitting);
    }

    [Fact]
    public void Ordering_operator_on_trigger_text_is_not_judged_on_membership()
    {
        var reference = Reference("light.brightness") with { StoredText = "150", ComparisonOperator = "gt" };

        CodeOf(reference, Descriptor(Brightness(min: 0, max: 100))).Should().Be(Fitting);
    }

    [Theory]
    [InlineData("lux", "device.capability.value-domain-changed")]
    [InlineData("percent", Fitting)]
    public void Expected_unit_is_compared_with_the_unit_the_source_declares(string expectedUnit, string? expected)
    {
        var reference = Reference("light.brightness") with { ExpectedUnit = expectedUnit };

        CodeOf(reference, Descriptor(Brightness(unit: "percent"))).Should().Be(expected);
    }

    [Fact]
    public void Source_without_a_unit_takes_the_unit_of_the_catalogue()
    {
        var reference = Reference("light.brightness") with { ExpectedUnit = "lux" };

        CodeOf(reference, Descriptor(Brightness())).Should().Be("device.capability.value-domain-changed");
        CodeOf(reference with { ExpectedUnit = "percent" }, Descriptor(Brightness())).Should().Be(Fitting);
    }

    [Fact]
    public void Source_that_declares_no_unit_anywhere_does_not_count_as_a_changed_unit()
    {
        var reference = Reference("light.custom") with { ExpectedUnit = "kWh" };
        var capability = new CapabilityAvailability("light.custom", CapabilityKind.Number, true, "Custom");

        CodeOf(reference, Descriptor(capability)).Should().Be(Fitting);
    }

    [Fact]
    public void Unit_kept_by_another_source_resolves()
    {
        var reference = Reference("light.brightness") with { ExpectedUnit = "percent" };

        CodeOf(reference, Descriptor(Brightness(unit: "lux")), Descriptor(Brightness(unit: "percent"))).Should().Be(Fitting);
    }

    [Fact]
    public void Changed_unit_is_found_with_an_ordering_operator_and_a_fitting_value()
    {
        var reference = Reference("light.brightness") with
        {
            StoredValue = DeviceCommandValue.Number("light.brightness", 50d),
            ComparisonOperator = "gt",
            ExpectedUnit = "lux",
        };

        CodeOf(reference, Descriptor(Brightness(unit: "percent"))).Should().Be("device.capability.value-domain-changed");
    }

    private static DeviceModelFindingCandidate? ResolveDescriptors(
        IReadOnlyList<CapabilityAvailabilityDescriptor?> descriptors,
        DeviceReference reference,
        RevalidationMode mode,
        IReadOnlyDictionary<ChannelRenumberKey, int?>? renumberedChannels = null,
        bool buttonListDropped = false) =>
        DeviceTargetResolver.Resolve(
            descriptors.Select(descriptor => descriptor is null ? Awaiting() : Described(descriptor)).ToArray(),
            reference, mode, renumberedChannels, buttonListDropped);

    private static DeviceSourceModel Described(CapabilityAvailabilityDescriptor descriptor) =>
        new(descriptor, descriptor.DeviceType.ToString(), HostOwned: false);

    private static DeviceSourceModel Awaiting(string deviceType = "Light") => new(null, deviceType, HostOwned: false);

    private static DeviceSourceModel HostOwned(string deviceType = "Light") => new(null, deviceType, HostOwned: true);

    private static readonly CapabilityAvailability LightOn = new("light.isOn", CapabilityKind.Toggle, true, "On");

    private static DeviceModelFindingCandidate? Structural(params DeviceSourceModel[] sources) =>
        DeviceTargetResolver.Resolve(sources, Reference("light.brightness"), RevalidationMode.Structural);

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Coordinator")]
    public void A_missing_target_is_an_error_beside_a_source_that_by_nature_has_no_descriptor(string deviceType)
    {
        var result = Structural(Described(Descriptor(LightOn)), new DeviceSourceModel(null, deviceType, HostOwned: false));

        result!.Code.Should().Be("device.capability.missing");
        result.Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public void A_missing_target_is_an_error_beside_a_host_owned_source()
    {
        var result = Structural(Described(Descriptor(LightOn)), HostOwned());

        result!.Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public void A_missing_target_is_a_warning_beside_a_typed_plugin_source_still_awaiting_its_descriptor()
    {
        var result = Structural(Described(Descriptor(LightOn)), Awaiting("Switch"));

        result!.Code.Should().Be("device.capability.missing");
        result.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void An_awaiting_source_keeps_the_warning_when_a_source_with_no_descriptor_by_nature_is_also_present()
    {
        Structural(Described(Descriptor(LightOn)), Awaiting(), new DeviceSourceModel(null, "Unknown", false), HostOwned())!
            .Severity.Should().Be(FindingSeverity.Warning);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Coordinator")]
    public void A_device_whose_only_source_has_no_descriptor_by_nature_gets_an_error_for_a_leftover_reference(string deviceType)
    {
        var result = Structural(new DeviceSourceModel(null, deviceType, HostOwned: false));

        result!.Code.Should().Be("device.capability.missing");
        result.Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public void A_device_whose_only_source_is_host_owned_gets_an_error_for_a_leftover_reference()
    {
        Structural(HostOwned())!.Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public void A_device_whose_only_source_is_awaiting_its_descriptor_gets_a_warning()
    {
        Structural(Awaiting())!.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void A_channel_reference_follows_the_same_rule()
    {
        var reference = Reference("switch.channels[2].isOn");

        DeviceTargetResolver.Resolve([Described(Descriptor(LightOn)), new DeviceSourceModel(null, "Coordinator", false)],
            reference, RevalidationMode.Structural)!.Severity.Should().Be(FindingSeverity.Error);
        DeviceTargetResolver.Resolve([Described(Descriptor(LightOn)), Awaiting()],
            reference, RevalidationMode.Structural)!.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void A_passthrough_loss_stays_a_warning_whatever_the_other_sources_are()
    {
        DeviceTargetResolver.Resolve([Described(Descriptor(LightOn)), HostOwned(), new DeviceSourceModel(null, "Unknown", false)],
            Reference("light.brightness"), RevalidationMode.Passthrough)!.Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void A_source_with_a_descriptor_resolving_the_target_settles_the_reference_whatever_the_others_are()
    {
        DeviceTargetResolver.Resolve([Described(Descriptor(LightOn)), Awaiting()],
            Reference("light.isOn"), RevalidationMode.Structural).Should().BeNull();
    }

    [Theory]
    [InlineData("Light", false, true)]
    [InlineData("light", false, true)]
    [InlineData("Camera", false, true)]
    [InlineData("SceneController", false, true)]
    [InlineData("Unknown", false, false)]
    [InlineData("Coordinator", false, false)]
    [InlineData("Light", true, false)]
    [InlineData("Generic", false, false)]
    [InlineData("999", false, false)]
    [InlineData("", false, false)]
    public void Only_a_plugin_owned_source_of_a_described_type_with_no_descriptor_is_awaiting(string deviceType, bool hostOwned, bool expected)
    {
        new DeviceSourceModel(null, deviceType, hostOwned).AwaitingDescription.Should().Be(expected);
    }

    [Fact]
    public void A_source_with_a_stored_descriptor_is_never_awaiting()
    {
        Described(Descriptor(LightOn)).AwaitingDescription.Should().BeFalse();
    }

    [Fact]
    public void Every_canonical_type_but_Unknown_and_Coordinator_is_awaiting_without_a_descriptor()
    {
        foreach (var type in Enum.GetValues<DeviceType>().Where(type => type is not (DeviceType.Unknown or DeviceType.Coordinator)))
            new DeviceSourceModel(null, type.ToString(), false).AwaitingDescription.Should().BeTrue(type.ToString());
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(3, false)]
    public void A_stored_member_value_outside_the_member_range_is_a_value_domain_finding(double stored, bool expectFinding)
    {
        var fridge = Descriptor(DeviceType.Appliance,
            new CapabilityAvailability("appliance.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, null, "Fridge", false) { Members = [new("targetTemperature", true, 2, 5, 1)] }],
            });
        const string key = "appliance.channels[1].targetTemperature";
        var write = new DeviceReference("scene", Guid.NewGuid(), "action", DeviceId, key, 1, null, DeviceReferenceKind.Write,
            StoredValue: DeviceCommandValue.Number(key, stored));

        var result = ResolveDescriptors([fridge], write, RevalidationMode.Structural);

        if (expectFinding)
            result!.Code.Should().Be(DeviceModelFindingCodes.CapabilityValueDomainChanged);
        else
            result.Should().BeNull();
    }

    [Fact]
    public void A_stored_member_value_is_checked_against_the_catalogue_range_when_the_channel_narrows_nothing()
    {
        var outlet = Descriptor(DeviceType.Outlet,
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, null, "Plug", true) { Members = [new("brightness", true)] }],
            });
        const string key = "outlet.channels[0].brightness";
        var write = new DeviceReference("scene", Guid.NewGuid(), "action", DeviceId, key, 0, null, DeviceReferenceKind.Write,
            StoredValue: DeviceCommandValue.Number(key, 250));

        ResolveDescriptors([outlet], write, RevalidationMode.Structural)!.Code
            .Should().Be(DeviceModelFindingCodes.CapabilityValueDomainChanged);
    }

    private static DeviceReference Reference(string key, bool isWrite = false) =>
        new("automation", Guid.NewGuid(), key, DeviceId, key, null, null, isWrite ? DeviceReferenceKind.Write : DeviceReferenceKind.StateRead);

    private static CapabilityAvailabilityDescriptor Descriptor(params CapabilityAvailability[] capabilities) =>
        Descriptor(DeviceType.Light, capabilities);

    private static CapabilityAvailabilityDescriptor Descriptor(DeviceType type, params CapabilityAvailability[] capabilities) =>
        new(type, capabilities);
}
