using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelGateDescriptorPersistenceTests
{
    [Fact]
    public void unknown_report_keeps_the_source_and_device_type_without_rehoming()
    {
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Camera,
            [new CapabilityAvailability("switch", CapabilityKind.Toggle, true, "Switch")]);
        var reported = stored with { DeviceType = DeviceType.Unknown };

        var decision = DeviceModelGate.ClassifyReport(stored, reported, DeviceType.Outlet, 1, false);

        decision.MatchedDescriptor.DeviceType.Should().Be(DeviceType.Camera);
        decision.Diff.Deltas.Should().BeEmpty();
        decision.RehomePlan.Action.Should().Be(DeviceRehomeAction.None);
        decision.RehomePlan.RetireOwner.Should().BeFalse();
    }

    [Fact]
    public void Unchanged_model_still_persists_materialised_labels_missing_from_the_stored_column()
    {
        using var column = ToColumn(Descriptor(new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug", true)],
        }));
        var incoming = Descriptor(new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug", true)],
        });

        var selected = Select(column, incoming);

        selected.Should().NotBeNull();
        selected!.Capabilities.Single().ChannelLabels.Should().ContainSingle()
            .Which.Should().Be(new ChannelLabel(7, "Plug"));
    }

    [Fact]
    public void Unchanged_model_with_nothing_enriched_persists_nothing()
    {
        var capability = new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels",
            ChannelLabels: [new ChannelLabel(7, "Plug")])
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug", true)],
        };
        using var column = ToColumn(Descriptor(capability));

        Select(column, Descriptor(capability)).Should().BeNull();
    }

    private static CapabilityAvailabilityDescriptor? Select(JsonDocument column, CapabilityAvailabilityDescriptor incoming)
    {
        var stored = DeviceProjection.DeserializeAvailabilityDescriptor(column);
        var matched = ChannelMatcher.Match(stored, incoming).Descriptor;
        var diff = DescriptorDiff.Compute(stored, matched, DeviceType.Outlet);
        var path = ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff);
        path.Kind.Should().Be(ModelChangePathKind.Unchanged);
        return DeviceModelGate.SelectDescriptorForPersistence(column, matched, path);
    }

    private static JsonDocument ToColumn(CapabilityAvailabilityDescriptor descriptor) =>
        JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);

    private static CapabilityAvailabilityDescriptor Descriptor(CapabilityAvailability capability) =>
        new(DeviceType.Outlet, [capability]);
}
