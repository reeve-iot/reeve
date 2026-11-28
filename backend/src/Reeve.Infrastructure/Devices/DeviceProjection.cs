using System.Text.Json;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Devices;

internal static class DeviceProjection
{
    public static CapabilityAvailabilityDescriptor? DeserializeAvailabilityDescriptor(JsonDocument? descriptorJson)
    {
        var descriptor = CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(descriptorJson);
        return AddChannelLabelCompatibility(descriptor);
    }

    private static CapabilityAvailabilityDescriptor? AddChannelLabelCompatibility(CapabilityAvailabilityDescriptor? descriptor)
    {
        if (descriptor is null) return null;
        if (descriptor.Capabilities is not { Count: > 0 }) return descriptor;
        List<CapabilityAvailability>? capabilities = null;
        for (var i = 0; i < descriptor.Capabilities.Count; i++)
        {
            var capability = descriptor.Capabilities[i];
            if (capability.Kind != CapabilityKind.Channel || capability.Channels is not { } channels
                || capability.ChannelLabels is { Count: > 0 }) continue;
            capabilities ??= new List<CapabilityAvailability>(descriptor.Capabilities);
            capabilities[i] = capability with
            {
                ChannelLabels = channels.Select(channel => new ChannelLabel(channel.Number, channel.Label)).ToArray(),
            };
        }

        return capabilities is null ? descriptor : descriptor with { Capabilities = capabilities };
    }




    public static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? BuildCanonicalState(
        CanonicalDeviceState? canonicalState,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        if (canonicalState is null)
        {
            return null;
        }

        return CanonicalDeviceStateMap.Build(canonicalState, descriptor);
    }

    public static IReadOnlyCollection<UnmappedPropertyResponse> MapUnmappedProperties(
        IReadOnlyList<CanonicalUnmappedProperty>? properties)
    {
        if (properties is null || properties.Count == 0)
        {
            return Array.Empty<UnmappedPropertyResponse>();
        }

        return properties
            .Select(p => new UnmappedPropertyResponse(
                p.Key,
                p.DisplayName ?? p.Key,
                p.ValueType.ToString(),
                p.CurrentValue,
                p.AllowedValues?.ToArray(),
                null,
                null,
                !p.Writable,
                p.Unit,
                p.Description))
            .ToArray();
    }

    public static IReadOnlyCollection<string>? ParseAllowedValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json);
        }
        catch
        {
            return null;
        }
    }
}
