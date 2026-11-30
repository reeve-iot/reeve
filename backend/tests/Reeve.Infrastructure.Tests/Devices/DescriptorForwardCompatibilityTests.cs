using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DescriptorForwardCompatibilityTests
{
    [Fact]
    public void Host_emitted_multi_gang_descriptor_carries_matching_channel_labels()
    {
        var device = new DiscoveredSwitchDevice(
            "switch-1", "Switch", null,
            Channels:
            [
                new DiscoveredSwitchChannel(0, "Left", "state_l1", true),
                new DiscoveredSwitchChannel(3, "Right", "state_l2", false),
            ]);

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(device)!;
        using var written = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        using var json = JsonDocument.Parse(written.RootElement.GetRawText());

        var channelCapability = json.RootElement.GetProperty("capabilities").EnumerateArray()
            .Single(capability => capability.GetProperty("key").GetString() == "switch.channels");
        var declarations = channelCapability.GetProperty("channels").EnumerateArray()
            .Select(channel => (Number: channel.GetProperty("number").GetInt32(), Label: channel.GetProperty("label").GetString()))
            .ToArray();
        var labels = channelCapability.GetProperty("channelLabels").EnumerateArray()
            .Select(channel => (Number: channel.GetProperty("index").GetInt32(), Label: channel.GetProperty("label").GetString()))
            .ToArray();

        labels.Should().Equal(declarations);
        DeviceProjection.DeserializeAvailabilityDescriptor(json)!.Capabilities.Single(c => c.Key == "switch.channels")
            .ChannelLabels.Should().BeEquivalentTo(new[] { new ChannelLabel(0, "Left"), new ChannelLabel(3, "Right") }, options => options.WithStrictOrdering());

        var futureDescriptor = JsonNode.Parse(written.RootElement.GetRawText())!.AsObject();
        futureDescriptor["capabilities"]!.AsArray().Add(JsonNode.Parse("""{"key":"future.thing","kind":99,"controllable":false,"label":"Future"}"""));
        using var lenientJson = JsonDocument.Parse(futureDescriptor.ToJsonString());
        DeviceProjection.DeserializeAvailabilityDescriptor(lenientJson)!.Capabilities.Single(c => c.Key == "switch.channels")
            .ChannelLabels.Should().BeEquivalentTo(new[] { new ChannelLabel(0, "Left"), new ChannelLabel(3, "Right") }, options => options.WithStrictOrdering());
    }

    private static JsonDocument PersistedDescriptorWithUnreadableKind()
    {
        var written = JsonSerializer.Serialize(
            new CapabilityAvailabilityDescriptor(DeviceType.Vacuum, new[]
            {
                new CapabilityAvailability("vacuum.activity", CapabilityKind.Enum, Controllable: false, Label: "Activity"),
                new CapabilityAvailability("vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas"),
                new CapabilityAvailability("vacuum.batteryLevel", CapabilityKind.Number, Controllable: false, Label: "Battery"),
            }),
            CapabilityDescriptorSerialization.Options);

        return JsonDocument.Parse(written.Replace(
            $"\"kind\":{(int)CapabilityKind.TokenSet}",
            "\"kind\":99",
            StringComparison.Ordinal));
    }

    [Fact]
    public void The_persisted_shape_really_does_store_the_device_type_as_an_ordinal()
    {
        using var json = PersistedDescriptorWithUnreadableKind();

        json.RootElement.GetProperty("deviceType").ValueKind.Should().Be(JsonValueKind.Number);
    }

    [Fact]
    public void A_capability_of_an_unknown_kind_is_skipped_and_the_rest_survive()
    {
        using var json = PersistedDescriptorWithUnreadableKind();

        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(json);

        descriptor.Should().NotBeNull("one unreadable capability must not blank the whole device");
        descriptor!.DeviceType.Should().Be(DeviceType.Vacuum);
        descriptor.Capabilities.Select(c => c.Key)
            .Should().Equal("vacuum.activity", "vacuum.batteryLevel");
    }

    [Fact]
    public void The_push_path_is_as_lenient_as_the_read_path()
    {
        using var json = PersistedDescriptorWithUnreadableKind();

        var descriptor = InfrastructureDeviceEventSink.DeserializeDescriptorForPush(json);

        descriptor.Should().NotBeNull();
        descriptor!.Capabilities.Select(c => c.Key).Should().Equal("vacuum.activity", "vacuum.batteryLevel");
    }

    [Fact]
    public void The_blueprint_resolver_is_as_lenient_as_the_read_path()
    {
        using var json = PersistedDescriptorWithUnreadableKind();

        var kinds = BlueprintEntityResolver.ParseDescriptorKinds(json);

        kinds.Keys.Should().BeEquivalentTo(new[] { "vacuum.activity", "vacuum.batteryLevel" });
    }

    [Fact]
    public void The_leniency_is_not_vacuum_shaped_and_a_light_keeps_its_other_controls()
    {
        var written = JsonSerializer.Serialize(
            new CapabilityAvailabilityDescriptor(DeviceType.Light, new[]
            {
                new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, Label: "Power"),
                new CapabilityAvailability("light.effect", CapabilityKind.OpenEnum, Controllable: true, Label: "Effect"),
                new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, Label: "Brightness"),
            }),
            CapabilityDescriptorSerialization.Options);

        using var json = JsonDocument.Parse(written.Replace(
            $"\"kind\":{(int)CapabilityKind.OpenEnum}", "\"kind\":99", StringComparison.Ordinal));

        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(json);

        descriptor!.DeviceType.Should().Be(DeviceType.Light);
        descriptor.Capabilities.Select(c => c.Key).Should().Equal("light.isOn", "light.brightness");
        InfrastructureDeviceEventSink.DeserializeDescriptorForPush(json)!.Capabilities
            .Select(c => c.Key).Should().Equal("light.isOn", "light.brightness");
    }

    [Fact]
    public void A_wholly_readable_descriptor_is_unchanged()
    {
        using var json = JsonSerializer.SerializeToDocument(
            new CapabilityAvailabilityDescriptor(DeviceType.Vacuum, new[]
            {
                new CapabilityAvailability("vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas"),
            }),
            CapabilityDescriptorSerialization.Options);

        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(json);

        descriptor!.Capabilities.Single().Kind.Should().Be(CapabilityKind.TokenSet);
    }

    [Fact]
    public void A_descriptor_whose_capabilities_are_ALL_unreadable_falls_back_to_the_catalog()
    {
        using var json = JsonDocument.Parse(
            $"{{\"deviceType\":{(int)DeviceType.Light},\"capabilities\":[{{\"key\":\"light.mystery\",\"kind\":99}}]}}");

        DeviceProjection.DeserializeAvailabilityDescriptor(json).Should().BeNull();
        InfrastructureDeviceEventSink.DeserializeDescriptorForPush(json).Should().BeNull();
    }

    [Fact]
    public void A_descriptor_that_declares_no_capabilities_at_all_is_kept_as_declared()
    {
        using var json = JsonDocument.Parse($"{{\"deviceType\":{(int)DeviceType.Light},\"capabilities\":[]}}");

        DeviceProjection.DeserializeAvailabilityDescriptor(json)!.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void An_exception_that_is_not_a_decoding_failure_is_not_swallowed()
    {
        var disposed = JsonDocument.Parse("{\"deviceType\":0,\"capabilities\":[]}");
        disposed.Dispose();

        var read = () => DeviceProjection.DeserializeAvailabilityDescriptor(disposed);

        read.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void A_descriptor_whose_DEVICE_type_is_unreadable_yields_null_rather_than_throwing()
    {
        using var json = JsonDocument.Parse("""{"deviceType":9999,"capabilities":[]}""");

        DeviceProjection.DeserializeAvailabilityDescriptor(json).Should().BeNull();
    }
}
