using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Infrastructure.Discovery;

internal static class DiscoveryMetadata
{
    public const string None = "{}";

    private static readonly string[] OfOneSighting = ["rssi", "manufacturerData", "messageType"];

    public static string OfTheDevice(string metadataJson)
    {
        var metadata = JsonNode.Parse(metadataJson)!.AsObject();
        foreach (var name in OfOneSighting)
        {
            metadata.Remove(name);
        }

        return metadata.ToJsonString();
    }

    public static bool IsReadable(string metadataJson)
    {
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson);
            return metadata.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
