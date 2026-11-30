using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class ModelFindingMessageTests
{
    private const string Key = "switch.channels";

    private static CapabilityAvailabilityDescriptor Declaring(params (int Number, string Label)[] channels) => new(DeviceType.Switch,
        [new CapabilityAvailability(Key, CapabilityKind.Channel, true, "Channels")
        {
            Channels = channels.Select(channel => new ChannelDeclaration(channel.Number, $"id{channel.Number}", channel.Label)).ToArray(),
        }]);

    private static DeviceReference Channel(int number, DeviceReferenceKind kind = DeviceReferenceKind.StateRead) =>
        new("scene", Guid.NewGuid(), $"action:a:switch.channels[{number}].isOn", Guid.NewGuid(), $"switch.channels[{number}].isOn", null, null, kind);

    private static string Message(DeviceReference reference, DeviceModelScanInput input, RevalidationMode mode = RevalidationMode.Structural) =>
        DeviceModelRevalidator.EvaluateReferences(input, [reference], mode, ScanScope.Complete).Findings.Should().ContainSingle().Which.Message;

    private static DeviceModelScanInput Input(CapabilityAvailabilityDescriptor descriptor, string? deviceName = "Hallway",
        IReadOnlyDictionary<ChannelRenumberKey, int?>? renumbered = null, IReadOnlyDictionary<ChannelRenumberKey, string>? labels = null,
        DeviceRetirement? retired = null, IReadOnlyDictionary<DeviceModelReferenceKey, string>? openLabels = null,
        IReadOnlyDictionary<ChannelRenumberKey, string>? operatorLabels = null) =>
        new(ScanSources.From([descriptor]), renumbered ?? new Dictionary<ChannelRenumberKey, int?>(), retired,
            DeviceName: deviceName, PriorChannelLabels: labels, OpenFindingLabels: openLabels, OperatorChannelLabels: operatorLabels);

    private static DeviceModelFindingProposal Proposal(DeviceReference reference, DeviceModelScanInput input) =>
        DeviceModelRevalidator.EvaluateReferences(input, [reference], RevalidationMode.Structural, ScanScope.Complete).Findings.Should().ContainSingle().Which;

    [Fact]
    public void A_removed_channel_is_named_with_the_label_it_had_and_the_device()
    {
        var labels = new Dictionary<ChannelRenumberKey, string> { [new(Key, 3)] = "Kitchen light" };

        Message(Channel(3), Input(Declaring((1, "One")), labels: labels))
            .Should().Be("Channel 3 (Kitchen light) of device 'Hallway' is no longer declared.");
    }

    [Fact]
    public void A_removed_channel_keeps_the_label_its_open_finding_holds_when_the_scan_has_none()
    {
        var reference = Channel(3);
        var held = new Dictionary<DeviceModelReferenceKey, string>
        {
            [new(reference.ObjectType, reference.ObjectId, reference.Reference)] = "Kitchen light",
        };

        var proposal = Proposal(reference, Input(Declaring((1, "One")), openLabels: held));

        proposal.Message.Should().Be("Channel 3 (Kitchen light) of device 'Hallway' is no longer declared.");
        proposal.ChannelLabel.Should().Be("Kitchen light");
    }

    [Fact]
    public void A_channel_the_plugin_renamed_is_named_by_its_new_label_not_the_held_one()
    {
        var reference = Channel(2, DeviceReferenceKind.Write);
        var held = new Dictionary<DeviceModelReferenceKey, string> { [new(reference.ObjectType, reference.ObjectId, reference.Reference)] = "Relay 2" };
        var renamed = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [new CapabilityAvailability(Key, CapabilityKind.Channel, false, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "id2", "Kitchen light", Controllable: false)],
        }]);

        var proposal = Proposal(reference, Input(renamed, openLabels: held));

        proposal.Message.Should().Be("Channel 2 (Kitchen light) of device 'Hallway' is no longer controllable.");
        proposal.ChannelLabel.Should().Be("Kitchen light");
    }

    [Fact]
    public void A_held_label_does_not_leak_onto_another_reference()
    {
        var held = new Dictionary<DeviceModelReferenceKey, string> { [new("scene", Guid.NewGuid(), "action:other")] = "Kitchen light" };

        Proposal(Channel(3), Input(Declaring((1, "One")), openLabels: held)).ChannelLabel.Should().BeNull();
    }

    [Fact]
    public void The_operators_own_channel_name_wins_over_the_plugins_label_and_the_held_one()
    {
        var reference = Channel(3);
        var held = new Dictionary<DeviceModelReferenceKey, string> { [new(reference.ObjectType, reference.ObjectId, reference.Reference)] = "Relay 3" };
        var plugin = new Dictionary<ChannelRenumberKey, string> { [new(Key, 3)] = "Switch 3" };
        var operatorNames = new Dictionary<ChannelRenumberKey, string> { [new(Key, 3)] = "Kitchen light" };

        Proposal(reference, Input(Declaring((1, "One")), labels: plugin, openLabels: held, operatorLabels: operatorNames)).Message
            .Should().Be("Channel 3 (Kitchen light) of device 'Hallway' is no longer declared.");
    }

    [Fact]
    public void A_removed_channel_without_a_known_label_is_named_by_its_number_alone()
    {
        Message(Channel(3), Input(Declaring((1, "One"))))
            .Should().Be("Channel 3 of device 'Hallway' is no longer declared.");
    }

    [Fact]
    public void A_channel_that_is_still_declared_takes_its_label_from_the_descriptor()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [new CapabilityAvailability(Key, CapabilityKind.Channel, false, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "id2", "Porch", Controllable: false)],
        }]);

        Message(Channel(2, DeviceReferenceKind.Write), Input(descriptor), RevalidationMode.Structural)
            .Should().Be("Channel 2 (Porch) of device 'Hallway' is no longer controllable.");
    }

    [Fact]
    public void A_renumbered_channel_names_the_old_number_the_new_one_and_the_old_label()
    {
        var renumbered = new Dictionary<ChannelRenumberKey, int?> { [new(Key, 2)] = 5 };
        var labels = new Dictionary<ChannelRenumberKey, string> { [new(Key, 2)] = "Porch" };

        Message(Channel(2), Input(Declaring((5, "Porch")), renumbered: renumbered, labels: labels))
            .Should().Be("Channel 2 (Porch) of device 'Hallway' moved to number 5.");
    }

    [Fact]
    public void A_button_is_named_as_a_button()
    {
        var button = new DeviceReference("automation", Guid.NewGuid(), "trigger:t:buttonIndex:2", Guid.NewGuid(), null, null, 2, DeviceReferenceKind.ButtonEvent);
        var remote = new CapabilityAvailabilityDescriptor(DeviceType.SceneController,
        [new CapabilityAvailability("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
        {
            Channels = [new ChannelDeclaration(1, "b1", "Top", Controllable: false)],
        }]);
        var labels = new Dictionary<ChannelRenumberKey, string> { [new("scenecontroller.channels", 2)] = "Bottom" };

        Message(button, Input(remote, deviceName: "Remote", labels: labels))
            .Should().Be("Button 2 (Bottom) of device 'Remote' is no longer declared.");
    }

    [Fact]
    public void A_missing_capability_names_the_key_and_the_device()
    {
        var reference = new DeviceReference("workflow", Guid.NewGuid(), "node:n1:brightness", Guid.NewGuid(), "brightness", null, null, DeviceReferenceKind.StateRead);

        Message(reference, Input(new CapabilityAvailabilityDescriptor(DeviceType.Light, [])))
            .Should().Be("Capability 'brightness' of device 'Hallway' is no longer declared.");
    }

    [Fact]
    public void A_replaced_device_is_named()
    {
        var reference = new DeviceReference("scene", Guid.NewGuid(), "action:a:device", Guid.NewGuid(), null, null, null, DeviceReferenceKind.Device);

        Message(reference, Input(Declaring(), retired: new DeviceRetirement(ReplacementExists: true)))
            .Should().Be("Device 'Hallway' was replaced by a device of another type.");
    }

    [Fact]
    public void An_orphaned_label_names_the_channel_and_the_device()
    {
        var label = new DeviceReference("device", Guid.NewGuid(), "label:switch.channels:3", Guid.NewGuid(), Key, 3, null, DeviceReferenceKind.ChannelLabel);

        Message(label, Input(Declaring((1, "One"))))
            .Should().Be("The saved label of channel 3 of device 'Hallway' refers to a channel that is no longer declared.");
    }

    [Fact]
    public void A_very_long_device_name_never_overflows_the_message_column()
    {
        Message(Channel(3), Input(Declaring((1, "One")), deviceName: new string('x', 600))).Length.Should().BeLessThanOrEqualTo(512);
    }

    [Fact]
    public void The_label_of_a_removed_channel_survives_in_the_delta_list_the_event_stored()
    {
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRemoved, DescriptorDeltaCategory.Breaking, Key, 3, Label: "Kitchen light"),
            new DescriptorDelta(DescriptorDeltaKind.ChannelLabelChanged, DescriptorDeltaCategory.Additive, Key, 1, 1, "Ignored"),
        }, CapabilityDescriptorSerialization.Options);

        var labels = ChannelRenumberMapReader.ReadLabels(deltas);

        labels.Should().ContainSingle().Which.Should().BeEquivalentTo(new KeyValuePair<ChannelRenumberKey, string>(new(Key, 3), "Kitchen light"));
    }

    [Fact]
    public void The_diff_records_the_label_a_removed_channel_had()
    {
        var before = Declaring((1, "One"), (3, "Kitchen light"));
        var after = Declaring((1, "One"));

        var removed = DescriptorDiff.Compute(before, after, DeviceType.Switch).Deltas.Should().ContainSingle(delta => delta.Kind == DescriptorDeltaKind.ChannelRemoved).Which;

        removed.Label.Should().Be("Kitchen light");
        removed.OldNumber.Should().Be(3);
    }
}
