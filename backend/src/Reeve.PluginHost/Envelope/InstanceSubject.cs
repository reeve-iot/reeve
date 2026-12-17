using System.Buffers;
using System.Text.Json;

namespace Reeve.PluginHost.Envelope;

internal static class InstanceSubject
{
    private const string Property = "instanceId";

    public static bool TryBind(ReadOnlyMemory<byte> payload, Guid instanceId, out ReadOnlyMemory<byte> bound)
    {
        bound = payload;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!property.NameEquals(Property) && !string.Equals(property.Name, Property, StringComparison.OrdinalIgnoreCase))
                    {
                        property.WriteTo(writer);
                    }
                    else if (property.Value.ValueKind != JsonValueKind.String || !property.Value.TryGetGuid(out var named) || named != instanceId)
                    {
                        return false;
                    }
                }

                writer.WriteString(Property, instanceId);
                writer.WriteEndObject();
            }

            bound = buffer.WrittenMemory.ToArray();
            return true;
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
