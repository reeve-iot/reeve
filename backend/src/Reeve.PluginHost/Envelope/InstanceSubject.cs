using System.Text.Json;

namespace Reeve.PluginHost.Envelope;

internal static class InstanceSubject
{
    private const string Property = "instanceId";

    public static bool Names(ReadOnlyMemory<byte> payload, Guid instanceId)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(Property, out var named)
                || (named.ValueKind == JsonValueKind.String && named.TryGetGuid(out var guid) && guid == instanceId);
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
