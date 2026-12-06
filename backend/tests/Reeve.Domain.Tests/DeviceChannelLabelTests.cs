using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class DeviceChannelLabelTests
{
    private static readonly Guid DeviceId = Guid.NewGuid();

    [Fact]
    public void Ctor_creates_label_with_normalised_values()
    {
        var id = Guid.NewGuid();
        var label = new DeviceChannelLabel(id, DeviceId, "outlet.channels", 1, "By the door");

        label.Id.Should().Be(id);
        label.LogicalDeviceId.Should().Be(DeviceId);
        label.CapabilityKey.Should().Be("outlet.channels");
        label.ChannelIndex.Should().Be(1);
        label.FriendlyName.Should().Be("By the door");
    }

    [Fact]
    public void Ctor_throws_when_id_empty()
    {
        var act = () => new DeviceChannelLabel(Guid.Empty, DeviceId, "outlet.channels", 1, "By the door");

        act.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Ctor_throws_when_logical_device_id_empty()
    {
        var act = () => new DeviceChannelLabel(Guid.NewGuid(), Guid.Empty, "outlet.channels", 1, "By the door");

        act.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Ctor_throws_when_capability_key_null_or_blank(string? capabilityKey)
    {
        var act = () => new DeviceChannelLabel(Guid.NewGuid(), DeviceId, capabilityKey!, 1, "By the door");

        act.Should().Throw<ArgumentException>().WithParameterName(nameof(capabilityKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Ctor_throws_when_friendly_name_null_or_blank(string? friendlyName)
    {
        var act = () => new DeviceChannelLabel(Guid.NewGuid(), DeviceId, "outlet.channels", 1, friendlyName!);

        act.Should().Throw<ArgumentException>().WithParameterName(nameof(friendlyName));
    }

    [Fact]
    public void Ctor_trims_capability_key_and_friendly_name()
    {
        var label = new DeviceChannelLabel(Guid.NewGuid(), DeviceId, "  outlet.channels  ", 2, "  By the door  ");

        label.CapabilityKey.Should().Be("outlet.channels");
        label.FriendlyName.Should().Be("By the door");
    }

    [Fact]
    public void SetFriendlyName_updates_and_trims()
    {
        var label = new DeviceChannelLabel(Guid.NewGuid(), DeviceId, "outlet.channels", 1, "Old");

        label.SetFriendlyName("  New name  ");

        label.FriendlyName.Should().Be("New name");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SetFriendlyName_throws_when_null_or_blank(string? friendlyName)
    {
        var label = new DeviceChannelLabel(Guid.NewGuid(), DeviceId, "outlet.channels", 1, "Old");

        var act = () => label.SetFriendlyName(friendlyName!);

        act.Should().Throw<ArgumentException>().WithParameterName(nameof(friendlyName));
    }
}
