using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class InstanceContractWireSamples
{
    private static readonly Guid UserId = Guid.Parse("5d0c7a1e-3b24-4f8e-9a61-2c7e8b4d1f03");
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var values = new Dictionary<string, JsonElement>
        {
            ["flag"] = JsonSerializer.SerializeToElement(true),
            ["none"] = JsonSerializer.SerializeToElement<string?>(null),
            ["nested"] = JsonDocument.Parse("""{"items":[{"name":"a"},1,null]}""").RootElement.Clone(),
        };

        Add("populated", new ViewBuildRequest(InstanceId, "status"), json.ViewBuildRequest);
        Add("populated", new ViewAnswer(new PluginViewContent("Markdown", "# Status")), json.ViewAnswer);
        Add("none", new ViewAnswer(null), json.ViewAnswer);
        Add("populated", new DiagnosticsData(values), json.DiagnosticsData);
        Add("empty", new DiagnosticsData(new Dictionary<string, JsonElement>()), json.DiagnosticsData);
        Add("populated", new DiagnosticsViewAnswer(new DiagnosticsViewDescriptor("Markdown", "fixture")), json.DiagnosticsViewAnswer);
        Add("none", new DiagnosticsViewAnswer(null), json.DiagnosticsViewAnswer);
        Add("populated", new RemovalDescribeRequest(InstanceId, "src-1"), json.RemovalDescribeRequest);
        Add("populated", new RemovalNotice("Also removes the pairing"), json.RemovalNotice);
        Add("none", new RemovalNotice(null), json.RemovalNotice);
        Add("populated", new SourcesRemovedRequest(InstanceId, ["a", "b"], ["c"], UserId), json.SourcesRemovedRequest);
        Add("unattributed", new SourcesRemovedRequest(InstanceId, ["a"], [], null), json.SourcesRemovedRequest);
        return entries;
    }
}
