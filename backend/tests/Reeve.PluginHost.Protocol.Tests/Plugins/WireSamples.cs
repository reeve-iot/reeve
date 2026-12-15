using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class WireSamples
{
    public static Dictionary<string, (object Value, JsonTypeInfo Info)> All()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        foreach (var source in new[]
        {
            FacadeWireTests.Entries(),
            PluginWireSamples.Entries(),
            EgressWireTests.Entries(),
            StorageWireTests.Entries(),
            FeedWireTests.Entries(),
            LeaseWireSamples.Entries(),
            FlowWireSamples.Entries(),
            InstanceContractWireSamples.Entries(),
            CameraWireSamples.Entries(),
            AdapterWireSamples.Entries(),
            DrainWireSamples.Entries(),
            ScriptHostWireSamples.Entries(),
        })
        {
            foreach (var (key, entry) in source)
            {
                entries.Add(key, entry);
            }
        }

        return entries;
    }
}
