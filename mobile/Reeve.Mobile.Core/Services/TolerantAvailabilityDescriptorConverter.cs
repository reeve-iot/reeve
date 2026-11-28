using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Services;

public sealed class TolerantAvailabilityDescriptorConverter : JsonConverter<CapabilityAvailabilityDescriptor>
{
    public override CapabilityAvailabilityDescriptor? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("A capability descriptor must be a JSON object.");
        }

        var deviceType = DeviceType.Unknown;
        var capabilities = new List<CapabilityAvailability>();
        foreach (var property in root.EnumerateObject())
        {
            if (Matches(property.Name, nameof(CapabilityAvailabilityDescriptor.DeviceType), options))
            {
                deviceType = property.Value.Deserialize<DeviceType>(options);
            }
            else if (Matches(property.Name, nameof(CapabilityAvailabilityDescriptor.Capabilities), options)
                && property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in property.Value.EnumerateArray())
                {
                    if (TryRead(element, options) is { } capability)
                    {
                        capabilities.Add(capability);
                    }
                }
            }
        }

        return new CapabilityAvailabilityDescriptor(deviceType, capabilities);
    }

    public override void Write(Utf8JsonWriter writer, CapabilityAvailabilityDescriptor value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName(NameOf(nameof(CapabilityAvailabilityDescriptor.DeviceType), options));
        JsonSerializer.Serialize(writer, value.DeviceType, options);
        writer.WritePropertyName(NameOf(nameof(CapabilityAvailabilityDescriptor.Capabilities), options));
        JsonSerializer.Serialize(writer, value.Capabilities, options);
        writer.WriteEndObject();
    }

    private static CapabilityAvailability? TryRead(JsonElement element, JsonSerializerOptions options)
    {
        try
        {
            return element.Deserialize<CapabilityAvailability>(options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Matches(string name, string member, JsonSerializerOptions options) =>
        string.Equals(name, NameOf(member, options),
            options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string NameOf(string member, JsonSerializerOptions options) =>
        options.PropertyNamingPolicy?.ConvertName(member) ?? member;
}
