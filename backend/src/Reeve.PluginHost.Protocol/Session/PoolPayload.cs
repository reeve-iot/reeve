using System.Buffers;
using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Session;

public static class PoolPayload
{
    private static readonly byte[] NullBytes = "null"u8.ToArray();

    public static ReadOnlyMemory<byte> Bytes(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return NullBytes;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            element.WriteTo(writer);
        }

        return buffer.WrittenMemory.ToArray();
    }

    public static JsonElement Element(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }
}
