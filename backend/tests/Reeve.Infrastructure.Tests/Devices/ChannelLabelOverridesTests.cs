using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class ChannelLabelOverridesTests
{
    private const string OutletChannelsKey = "outlet.channels";

    private static DeviceChannelLabel Override(string capabilityKey, int channelIndex, string friendlyName)
        => new(Guid.NewGuid(), Guid.NewGuid(), capabilityKey, channelIndex, friendlyName);

    private static CapabilityAvailabilityDescriptor TwoGangOutlet()
        => new(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability(
                    OutletChannelsKey,
                    CapabilityKind.Channel,
                    Controllable: true,
                    Label: "Channels",
                    ChannelLabels: new[]
                    {
                        new ChannelLabel(0, "Channel 1"),
                        new ChannelLabel(1, "Channel 2"),
                    }),
            });

    [Fact]
    public void Apply_MatchedOverride_ReturnsNewDescriptorWithRewrittenLabel()
    {
        var descriptor = TwoGangOutlet();
        var overrides = new[] { Override(OutletChannelsKey, 0, "Kitchen Light") };

        var result = ChannelLabelOverrides.Apply(descriptor, overrides);

        result.Should().NotBeNull();
        result.Should().NotBeSameAs(descriptor);
        result!.DeviceType.Should().Be(descriptor.DeviceType);
        result.Capabilities.Should().HaveCount(1);

        var cap = result.Capabilities[0];
        cap.Key.Should().Be(OutletChannelsKey);
        cap.Kind.Should().Be(CapabilityKind.Channel);
        cap.Controllable.Should().BeTrue();
        cap.Label.Should().Be("Channels");
        cap.ChannelLabels.Should().NotBeNull();
        cap.ChannelLabels![0].Should().Be(new ChannelLabel(0, "Kitchen Light"));
        cap.ChannelLabels[1].Should().Be(new ChannelLabel(1, "Channel 2"));
    }

    [Fact]
    public void Apply_MatchedOverride_DoesNotMutateInput()
    {
        var descriptor = TwoGangOutlet();
        var overrides = new[] { Override(OutletChannelsKey, 0, "Kitchen Light") };

        _ = ChannelLabelOverrides.Apply(descriptor, overrides);

        descriptor.Capabilities[0].ChannelLabels![0].Label.Should().Be("Channel 1");
        descriptor.Capabilities[0].ChannelLabels![1].Label.Should().Be("Channel 2");
    }

    [Fact]
    public void Apply_DeclaredChannelsKeepsChannelLabelsInAgreement()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability(OutletChannelsKey, CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(0, "first", "Left"), new ChannelDeclaration(1, "second", "Right")],
        }]);

        var result = ChannelLabelOverrides.Apply(descriptor, [Override(OutletChannelsKey, 1, "Kitchen Plug")]);

        result!.Capabilities[0].Channels![1].Label.Should().Be("Kitchen Plug");
        result.Capabilities[0].ChannelLabels.Should().BeEquivalentTo(
            new[] { new ChannelLabel(0, "Left"), new ChannelLabel(1, "Kitchen Plug") });
    }

    [Fact]
    public void Apply_KeyCaseDiffers_DoesNotMatch_ReturnsSameReference()
    {
        var descriptor = TwoGangOutlet();
        var overrides = new[] { Override("OUTLET.CHANNELS", 0, "Kitchen Light") };

        var result = ChannelLabelOverrides.Apply(descriptor, overrides);

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_NonChannelCapabilityAndUnmatchedLabel_PassThroughUntouched()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability("outlet.energy", CapabilityKind.Number, Controllable: false, Label: "Energy", Unit: "kWh"),
                new CapabilityAvailability(
                    OutletChannelsKey,
                    CapabilityKind.Channel,
                    Controllable: true,
                    Label: "Channels",
                    ChannelLabels: new[]
                    {
                        new ChannelLabel(0, "Channel 1"),
                        new ChannelLabel(1, "Channel 2"),
                    }),
            });
        var overrides = new[] { Override(OutletChannelsKey, 1, "Right Gang") };

        var result = ChannelLabelOverrides.Apply(descriptor, overrides);

        result.Should().NotBeSameAs(descriptor);
        result!.Capabilities[0].Should().BeSameAs(descriptor.Capabilities[0]);
        result.Capabilities[1].ChannelLabels![0].Should().Be(new ChannelLabel(0, "Channel 1"));
        result.Capabilities[1].ChannelLabels![1].Should().Be(new ChannelLabel(1, "Right Gang"));
    }

    [Fact]
    public void Apply_OverrideForUndeclaredIndex_IsInert_ReturnsSameReference()
    {
        var descriptor = TwoGangOutlet();
        var overrides = new[] { Override(OutletChannelsKey, 7, "Ghost Gang") };

        var result = ChannelLabelOverrides.Apply(descriptor, overrides);

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_NullDescriptor_ReturnsNull()
    {
        var overrides = new[] { Override(OutletChannelsKey, 0, "Kitchen Light") };

        var result = ChannelLabelOverrides.Apply(null, overrides);

        result.Should().BeNull();
    }

    [Fact]
    public void Apply_EmptyOverrides_ReturnsSameReference()
    {
        var descriptor = TwoGangOutlet();

        var result = ChannelLabelOverrides.Apply(descriptor, Array.Empty<DeviceChannelLabel>());

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_NoChannelCapability_ReturnsSameReference()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability("outlet.energy", CapabilityKind.Number, Controllable: false, Label: "Energy", Unit: "kWh"),
            });
        var overrides = new[] { Override(OutletChannelsKey, 0, "Kitchen Light") };

        var result = ChannelLabelOverrides.Apply(descriptor, overrides);

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_ChannelCapabilityWithNullLabels_ReturnsSameReference()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability(OutletChannelsKey, CapabilityKind.Channel, Controllable: true, Label: "Channels"),
            });
        var overrides = new[] { Override(OutletChannelsKey, 0, "Kitchen Light") };

        var result = ChannelLabelOverrides.Apply(descriptor, overrides);

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_UsesStableChannelNumberForDeclarationLabelOverrides()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability(OutletChannelsKey, CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(42, "shelf", "Outlet", true)],
        }]);

        var result = ChannelLabelOverrides.Apply(descriptor, [Override(OutletChannelsKey, 42, "Coffee")]);

        result!.Capabilities[0].Channels.Should().ContainSingle()
            .Which.Should().Be(new ChannelDeclaration(42, "shelf", "Coffee", true));
        descriptor.Capabilities[0].Channels![0].Label.Should().Be("Outlet");
    }

    [Fact]
    public void Apply_SourceLabels_NameTheChannelByCanonicalKey()
    {
        var descriptor = TwoGangOutlet();

        var result = ChannelLabelOverrides.Apply(
            descriptor, new Dictionary<string, string> { ["outlet.channels[1].isOn"] = "Lamp" });

        result!.Capabilities[0].ChannelLabels.Should().Equal(new ChannelLabel(0, "Channel 1"), new ChannelLabel(1, "Lamp"));
        descriptor.Capabilities[0].ChannelLabels![1].Label.Should().Be("Channel 2");
    }

    [Fact]
    public void Apply_SourceLabelsThatMatchNoChannelShape_LeaveTheDescriptorUntouched()
    {
        var descriptor = TwoGangOutlet();

        ChannelLabelOverrides.Apply(descriptor, new Dictionary<string, string> { ["outlet.power"] = "Lamp" })
            .Should().BeSameAs(descriptor);
        ChannelLabelOverrides.Apply(descriptor, new Dictionary<string, string>())
            .Should().BeSameAs(descriptor);
    }
}
