using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class DrainWireSamples
{
    public static readonly byte[] Marker = [0x73, 0x65, 0x63, 0x72, 0x65, 0x74, 0x2D, 0x64, 0x72, 0x61, 0x69, 0x6E];

    private static readonly Guid InstanceId = Guid.Parse("4e8b1d20-6c35-4a97-b0f2-9d7c3a5e8b14");

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        Add("populated", new DrainState(Marker), json.DrainState);
        Add("empty", new DrainState([]), json.DrainState);
        Add("absent", new DrainState(null), json.DrainState);
        Add("populated", new DrainRestoreRequest(InstanceId, Marker), json.DrainRestoreRequest);
        Add("empty", new DrainRestoreRequest(InstanceId, []), json.DrainRestoreRequest);
        return entries;
    }
}
