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

    private static CapabilityAvailability Channel(string key, int number, string id) => new(key, CapabilityKind.Channel, true, key)
    { Channels = [new ChannelDeclaration(number, id, key)] };
}
