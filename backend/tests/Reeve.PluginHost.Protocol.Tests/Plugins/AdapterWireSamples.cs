using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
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
        var instance = new WorkloadInstanceRef(InstanceId, "wl-1");
        var observation = new ObservationWire(instance, Guid.Parse("a1b2c3d4-0000-4000-8000-000000000001"), 42, "vendor.frame", "{\"key\":\"" + Marker + "\"}", "msg-7", new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero));
        Add("populated", new ObserveRequest(InstanceId, observation), json.ObserveRequest);
        Add("empty-payload", new ObserveRequest(InstanceId, observation with { PayloadJson = string.Empty }), json.ObserveRequest);
        Add("populated", new ObservationGapRequest(InstanceId, instance, ObservationGapReasonWire.ObserverFailed), json.ObservationGapRequest);
        Add("populated", new CheckpointRequest(InstanceId, instance), json.CheckpointRequest);
        Add("present", new CheckpointAnswer(new CheckpointWire("{\"state\":\"" + Marker + "\"}", true)), json.CheckpointAnswer);
        Add("absent", new CheckpointAnswer(null), json.CheckpointAnswer);
        Add("populated", new CheckpointRestoreRequest(InstanceId, instance, "{\"state\":\"" + Marker + "\"}"), json.CheckpointRestoreRequest);
        return entries;
    }
}
