using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class InstanceContractWireSamples
{
    public const string Marker = "provider-marker-value-4c1d";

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

        var location = new NetworkLocationWire("192.0.2.10", 5540);
        var descriptor = new DeviceDescriptorWire(4660, 22, 257);
        var result = new OnboardingResultWire(location, Marker, descriptor);
        var thread = new OnboardingContextWire(new ThreadDatasetWire(Marker, "border-agent-1"));
        var headers = new Dictionary<string, string> { ["x-one"] = Marker, ["accept"] = "text/plain" };

        Add("populated", new Candidates([new CandidateWire("mdns", "dev-1", "pool-fixture", values), new CandidateWire("ssdp", "dev-2", null, new Dictionary<string, JsonElement>())]), json.Candidates);
        Add("empty", new Candidates([]), json.Candidates);
        Add("populated", new OnboardingContextWire(new ThreadDatasetWire(Marker, "border-agent-1")), json.OnboardingContextWire);
        Add("no-dataset", new OnboardingContextWire(null), json.OnboardingContextWire);
        Add("no-border-agent", new ThreadDatasetWire(Marker, null), json.ThreadDatasetWire);
        Add("populated", location, json.NetworkLocationWire);
        Add("populated", descriptor, json.DeviceDescriptorWire);
        Add("populated", result, json.OnboardingResultWire);
        Add("populated", new OnboardingCompleteRequest(InstanceId, result, thread), json.OnboardingCompleteRequest);
        Add("no-dataset", new OnboardingCompleteRequest(InstanceId, result, new OnboardingContextWire(null)), json.OnboardingCompleteRequest);
        foreach (var status in Enum.GetValues<CommissionStatusWire>())
        {
            Add(status.ToString(), new CommissionResultWire("node-1", "fabric-1", status), json.CommissionResultWire);
        }

        Add("populated", new HttpRequestWire("POST", "/hook", "a=1", headers, Marker), json.HttpRequestWire);
        Add("minimal", new HttpRequestWire("GET", "/", null, new Dictionary<string, string>(), null), json.HttpRequestWire);
        Add("populated", new HttpHandleRequest(InstanceId, new HttpRequestWire("POST", "/hook", "a=1", headers, Marker)), json.HttpHandleRequest);
        Add("populated", new HttpResponseWire(201, headers, Marker), json.HttpResponseWire);
        Add("empty", new HttpResponseWire(204, new Dictionary<string, string>(), null), json.HttpResponseWire);
        return entries;
    }
}
