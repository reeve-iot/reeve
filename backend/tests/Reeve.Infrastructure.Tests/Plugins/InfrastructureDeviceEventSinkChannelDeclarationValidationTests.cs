using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkChannelDeclarationValidationTests
{
    [Fact]
    public void HasInvalidChannelDeclaration_rejects_channel_capability_with_no_declarations()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType: DeviceType.Switch,
            Capabilities:
            [
                new CapabilityAvailability(
                    Key: "switch.channels",
                    Kind: CapabilityKind.Channel,
                    Controllable: true,
                    Label: "Channels",
                    ChannelLabels: null)
            ]
        );

        var isInvalid = InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(
            descriptor, out var capabilityKey, out var reason);

        isInvalid.Should().BeTrue("channel capability with no declarations must be rejected");
        capabilityKey.Should().Be("switch.channels");
        reason.Should().Be("channel capability has no declarations");
    }

    [Fact]
    public void HasInvalidChannelDeclaration_accepts_channel_labels_as_declarations()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType: DeviceType.Switch,
            Capabilities:
            [
                new CapabilityAvailability(
                    Key: "switch.channels",
                    Kind: CapabilityKind.Channel,
                    Controllable: true,
                    Label: "Channels",
                    ChannelLabels: [new ChannelLabel(0, "Default")])
            ]
        );

        var isInvalid = InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(
            descriptor, out _, out _);

        isInvalid.Should().BeFalse("channel labels declare channel membership");
    }

    [Fact]
    public void HasInvalidChannelDeclaration_accepts_channel_capability_with_channel_declarations()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType: DeviceType.Switch,
            Capabilities:
            [
                new CapabilityAvailability(
                    Key: "switch.channels",
                    Kind: CapabilityKind.Channel,
                    Controllable: true,
                    Label: "Channels",
                    ChannelLabels: null)
                {
                    Channels = [new ChannelDeclaration(0, null, "Default")]
                }
            ]
        );

        var isInvalid = InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(
            descriptor, out _, out _);

        isInvalid.Should().BeFalse("channel capability with Channels must be accepted");
    }

    [Fact]
    public void HasInvalidChannelDeclaration_rejects_empty_channel_declarations_array()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType: DeviceType.Switch,
            Capabilities:
            [
                new CapabilityAvailability(
                    Key: "switch.channels",
                    Kind: CapabilityKind.Channel,
                    Controllable: true,
                    Label: "Channels",
                    ChannelLabels: null)
                {
                    Channels = []
                }
            ]
        );

        var isInvalid = InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(
            descriptor, out var capabilityKey, out var reason);

        isInvalid.Should().BeTrue("empty Channels array must be rejected");
        capabilityKey.Should().Be("switch.channels");
        reason.Should().Be("channel list has no declarations");
    }

    [Fact]
    public void HasInvalidChannelDeclaration_rejects_duplicate_keys_and_numbers_across_capabilities()
    {
        var duplicateKey = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [new("same", CapabilityKind.Toggle, true, "A"), new("same", CapabilityKind.Toggle, true, "B")]);
        var duplicateNumber = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [Channel("a", 0, "id-a"), Channel("b", 0, "id-b")]);

        InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(duplicateKey, out _, out _).Should().BeTrue();
        InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(duplicateNumber, out _, out _).Should().BeTrue();
    }

    [Fact]
    public void HasInvalidChannelDeclaration_rejects_a_channel_identity_used_twice_within_one_capability()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new("a", CapabilityKind.Channel, true, "a")
            { Channels = [new ChannelDeclaration(0, "same-id", "One"), new ChannelDeclaration(1, "same-id", "Two")] },
        ]);

        InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(descriptor, out var capabilityKey, out _).Should().BeTrue();
        capabilityKey.Should().Be("a");
    }

    [Fact]
    public void HasInvalidChannelDeclaration_accepts_one_channel_identity_in_two_capabilities_of_a_device()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [Channel("a", 0, "shared-id"), Channel("b", 1, "shared-id")]);

        InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(descriptor, out _, out _).Should().BeFalse();
    }

    public static TheoryData<string, CapabilityAvailabilityDescriptor, string, string> RefusedDeclarations => new()
    {
        {
            "duplicate keys",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch,
                [new("same", CapabilityKind.Toggle, true, "A"), new("same", CapabilityKind.Toggle, true, "B")]),
            "", "duplicate capability keys"
        },
        {
            "one number twice in one capability",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [
                new("a", CapabilityKind.Channel, true, "a")
                { Channels = [new ChannelDeclaration(3, "one", "One"), new ChannelDeclaration(3, "two", "Two")] },
            ]),
            "a", "multiple declarations use the same channel number"
        },
        {
            "one number in two capabilities",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch, [Channel("a", 0, "id-a"), Channel("b", 0, "id-b")]),
            "b", "channel numbers must be unique within a device"
        },
        {
            "empty labels",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch,
                [new("a", CapabilityKind.Channel, true, "a", ChannelLabels: [])]),
            "a", "channel labels have no declarations"
        },
        {
            "one label index twice",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch,
                [new("a", CapabilityKind.Channel, true, "a", ChannelLabels: [new ChannelLabel(1, "One"), new ChannelLabel(1, "Again")])]),
            "a", "multiple channel labels use the same index"
        },
        {
            "a label reusing a declared number",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch,
                [Channel("a", 2, "id-a"), new("b", CapabilityKind.Channel, true, "b", ChannelLabels: [new ChannelLabel(2, "Two")])]),
            "b", "channel numbers must be unique within a device"
        },
    };

    [Theory]
    [MemberData(nameof(RefusedDeclarations))]
    public void HasInvalidChannelDeclaration_names_the_capability_and_the_reason_it_refuses(
        string scenario, CapabilityAvailabilityDescriptor descriptor, string expectedKey, string expectedReason)
    {
        var isInvalid = InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(descriptor, out var capabilityKey, out var reason);

        isInvalid.Should().BeTrue(scenario);
        capabilityKey.Should().Be(expectedKey, scenario);
        reason.Should().Be(expectedReason, scenario);
    }

    [Fact]
    public void HasInvalidChannelDeclaration_accepts_labels_and_declarations_on_distinct_numbers_and_ignores_other_kinds()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new("switch.backlight", CapabilityKind.Toggle, true, "Backlight"),
            Channel("a", 0, "id-a"),
            new("b", CapabilityKind.Channel, true, "b", ChannelLabels: [new ChannelLabel(1, "One"), new ChannelLabel(2, "Two")]),
        ]);

        InfrastructureDeviceEventSink.HasInvalidChannelDeclaration(descriptor, out var capabilityKey, out var reason).Should().BeFalse();
        capabilityKey.Should().BeEmpty();
        reason.Should().BeEmpty();
    }

    private static CapabilityAvailability Channel(string key, int number, string id) => new(key, CapabilityKind.Channel, true, key)
    { Channels = [new ChannelDeclaration(number, id, key)] };
}
