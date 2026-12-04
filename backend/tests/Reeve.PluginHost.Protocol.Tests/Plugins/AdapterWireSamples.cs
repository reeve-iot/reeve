using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class AdapterWireSamples
{
    public const string Marker = "adapter-marker-value-3a7c";

    private static readonly Guid InstanceId = Guid.Parse("4e8b1d20-6c35-4a97-b0f2-9d7c3a5e8b14");

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var state = JsonDocument.Parse("{\"externalId\":\"dev-1\",\"telemetry\":{\"temperature\":21.5,\"label\":\"" + Marker + "\",\"nested\":{\"a\":[1,null]}}}").RootElement.Clone();

        Add("populated", new AdapterMessageRequest(InstanceId, state), json.AdapterMessageRequest);
        Add("scalar", new AdapterMessageRequest(InstanceId, JsonSerializer.SerializeToElement(1)), json.AdapterMessageRequest);
        Add("populated", new AdapterDataFrameRequest(InstanceId, "vendor.frame", "{\"key\":\"" + Marker + "\"}"), json.AdapterDataFrameRequest);
        Add("empty-payload", new AdapterDataFrameRequest(InstanceId, "vendor.frame", string.Empty), json.AdapterDataFrameRequest);
        return entries;
    }
}
