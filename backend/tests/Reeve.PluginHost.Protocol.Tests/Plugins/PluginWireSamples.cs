using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class PluginWireSamples
{
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    private static BlockTypeDescriptor Block()
    {
        var port = new BlockPortDescriptor("Value", "Value", "Collection<$T>", true, ["a", "b"], [new BlockScopeVariableDescriptor("item", "$T")], true);
        return new BlockTypeDescriptor(
            "reeve.demo.block", "Block", "A block", "Demo",
            [port], [port],
            [new BlockConfigFieldDescriptor("mode", "Mode", BlockConfigFieldType.Enum, true, "a", "The mode", ["a", "b"])],
            true, true, "demo", true, true, true,
            [new BlockTypeParameterDescriptor("T", ["Number"])],
            [new BlockSubCanvasDescriptor("Body", [port], [port])],
            true, true, true, "workflow");
    }

    private static TriggerTypeDescriptor Trigger() =>
        new(
            "reeve.demo.trigger", "Trigger", "A trigger",
            [
                new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "The host"),
                new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null)
                {
                    Options = [new PluginConfigFieldOption("a", "Alpha")],
                },
            ],
            [new TriggerPayloadFieldDescriptor("deviceId", "String", "The device")]);

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info) where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var descriptor = new PluginTypeDescriptor("reeve.demo", new PluginFactoryDescriptor(
            "Demo", "A demo plugin", PluginCategory.InputOutput,
            [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "The host")],
            [], ["network"], ["Light"], ["*.example.com"], true), new PluginPartsDescriptor([Block()], [Trigger()], [new AlertSubscriberDescriptor("Demo.AlertSubscriber")]));
        var fan = new FanDevice(InstanceId, "src", "Fan", true, At, true) { ReportedKeys = new HashSet<string> { "isOn" } };
        var command = new DeviceCommand(DeviceType.Light, [DeviceCommandValue.Toggle("isOn", true)]);

        Add("populated", new DescribeTypeRequest("/plugins/demo.dll", "reeve.demo", null), json.DescribeTypeRequest);
        Add("fetched", new DescribeTypeRequest("lib/net11.0/demo.dll", "reeve.demo", "digest"), json.DescribeTypeRequest);
        Add("populated", new PluginFilesListRequest("reeve.demo", "digest"), json.PluginFilesListRequest);
        Add("populated", new PluginFilesListResponse([new PluginFileEntry("lib/net11.0/demo.dll", 1024, "ab12")]), json.PluginFilesListResponse);
        Add("empty", new PluginFilesListResponse([]), json.PluginFilesListResponse);
        Add("populated", new PluginFileReadRequest("reeve.demo", "digest", "lib/net11.0/demo.dll", 256), json.PluginFileReadRequest);
        Add("populated", new PluginFileChunk([1, 2, 3], true), json.PluginFileChunk);
        Add("populated", descriptor, json.PluginTypeDescriptor);
        Add("populated", PluginDeclarations.Of(descriptor), PluginDeclarationJsonContext.Default.PluginDeclaration);
        Add("blocks-only", new PluginTypeDescriptor("reeve.demo", null, new PluginPartsDescriptor([Block()], [], [])), json.PluginTypeDescriptor);
        Add("populated", new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", ["network"], false, ["Light"], 2, ["devices"], null, 10_000, null), json.ScopeGrant);
        Add("fetched", new ScopeGrant("reeve.demo", "lib/net11.0/demo.dll", "ab12", "replica", ["network"], false, ["Light"], 2, ["devices"], null, 10_000, "digest"), json.ScopeGrant);
        Add("populated", new CreateInstanceRequest(InstanceId, Guid.NewGuid(), new Dictionary<string, string> { ["host"] = "x" }, new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", ["network"], false, ["Light"], 2, ["devices"], null, 10_000, null)), json.CreateInstanceRequest);
        var facts = new InstanceFacts("mdns", "matter", "Matter", ["alpha", "beta"], 5, "1.2.3");
        var menu = new InstanceMenu(
            [new PluginViewDescriptor("status", "Status")],
            [new MenuNavEntry("Status", "status", "chart")],
            [new ActionFlowEntry("pair", "Pair", "camera")],
            [new MenuFailure(MenuFailure.Navigation, "InvalidOperationException")]);
        var health = new PluginHealthReport(PluginHealthStatus.Healthy, null, At);

        Add("populated", new CreateInstanceResponse(new InstanceCapabilities([InstanceContracts.Input, InstanceContracts.Views, InstanceContracts.Onboarding], facts)), json.CreateInstanceResponse);
        Add("populated", new InstanceCapabilities([InstanceContracts.Discovery], facts), json.InstanceCapabilities);
        Add("none", new InstanceCapabilities([], new InstanceFacts(null, null, null, null, null, null)), json.InstanceCapabilities);
        Add("populated", facts, json.InstanceFacts);
        Add("populated", new StartInstanceResponse(health, menu), json.StartInstanceResponse);
        Add("populated", menu, json.InstanceMenu);
        Add("unavailable", new InstanceMenu(null, null, null, []), json.InstanceMenu);
        Add("populated", new MenuNavEntry("Status", "status", "chart"), json.MenuNavEntry);
        Add("no-icon", new MenuNavEntry("Status", "status", null), json.MenuNavEntry);
        Add("populated", new ActionFlowEntry("pair", "Pair", "camera"), json.ActionFlowEntry);
        Add("populated", new MenuFailure(MenuFailure.Views, "TimeoutException"), json.MenuFailure);
        Add("populated", new InstanceRef(InstanceId), json.InstanceRef);
        Add("populated", new InstanceSpecRequest(InstanceId, "reeve.demo", 4, "ab12", null, null), json.InstanceSpecRequest);
        Add("not-exported", new InstanceSpecRequest(InstanceId, "reeve.demo", 4, "ab12", null, new DescribeRefusal("type_not_found", "The assembly exports no plugin type 'reeve.demo'.")), json.InstanceSpecRequest);
        Add("populated", new InstanceSpecResponse(new CreateInstanceRequest(InstanceId, Guid.NewGuid(), new Dictionary<string, string> { ["host"] = "x" }, new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", ["network"], false, ["Light"], 2, ["devices"], null, 10_000, null)), "replica-a"), json.InstanceSpecResponse);
        Add("populated", new InstanceReleaseRequest(InstanceId, Guid.NewGuid()), json.InstanceReleaseRequest);
        Add("populated", new OpenScopeRequest(InstanceId, Guid.NewGuid(), new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", ["network"], false, ["Light"], 2, ["devices"], null, 10_000, null)), json.OpenScopeRequest);
        Add("populated", new ScopeRef(InstanceId), json.ScopeRef);
        Add("populated", new TypeReleaseRequest("reeve.demo"), json.TypeReleaseRequest);
        Add("populated", new ResyncRequest(InstanceId), json.ResyncRequest);
        Add("populated", new RawCommandRequest(InstanceId, "src", "toggle", "{}"), json.RawCommandRequest);
        Add("populated", new TypedCommandRequest(InstanceId, "src", command), json.TypedCommandRequest);
        Add("populated", new RedescribeRequest(InstanceId, "src", new RedescribeOptions(true, false)), json.RedescribeRequest);
        Add("described", new RedescribeAnswer(RedescribeAnswer.Described, [], [], [], null), json.RedescribeAnswer);
        Add("refused", new RedescribeAnswer(RedescribeAnswer.Unreachable, null, null, null, "offline"), json.RedescribeAnswer);
        Add("populated", new NotifyRequest(InstanceId, "title", "message", "info", InstanceId), json.NotifyRequest);
        Add("unaddressed", new NotifyRequest(InstanceId, "title", "message", null, null), json.NotifyRequest);
        Add("populated", new TestNotifyResponse([new NotificationChannelResult("push", true, null)]), json.TestNotifyResponse);
        Add("populated", new AuditRequest(InstanceId, "created", "device", InstanceId, InstanceId, JsonElement.Parse("""{"a":1}""")), json.AuditRequest);
        Add("unattributed", new AuditRequest(InstanceId, "created", "device", null, null, null), json.AuditRequest);
        Add("availability", DeviceEventRequest.Create(InstanceId, DeviceEventRequest.Availability, "src", online: true, observedAtUtc: At), json.DeviceEventRequest);
        Add("state", DeviceEventRequest.Create(InstanceId, DeviceEventRequest.State, "src", stateJson: "{}", canonicalState: PoolCanonicalStates.ToWire(fan), observedAtUtc: At), json.DeviceEventRequest);
        Add("populated", PoolCanonicalStates.ToWire(fan), json.PoolCanonicalState);
        Add("populated", new RaiseIssueRequest(InstanceId, "code", IssueSeverity.Error, "message", "hint", "flow", new Dictionary<string, JsonElement> { ["a"] = JsonElement.Parse("1") }, "subject", "https://example.com/docs"), json.RaiseIssueRequest);
        Add("minimal", new RaiseIssueRequest(InstanceId, "code", IssueSeverity.Warning, "message", null, null, null, null, null), json.RaiseIssueRequest);
        Add("populated", new ClearIssueRequest(InstanceId, "code", "subject"), json.ClearIssueRequest);
        Add("populated", new ProtectRequest(InstanceId, [1, 2, 3]), json.ProtectRequest);
        Add("populated", new ProtectResponse([1, 2, 3]), json.ProtectResponse);
        var blockInputs = new Dictionary<string, JsonElement> { ["Text"] = JsonElement.Parse("\"a\""), ["Count"] = JsonElement.Parse("3") };
        Add("populated", new BlockExecuteRequest("reeve.demo.block", blockInputs, "node-1", InstanceId, InstanceId, ["Out"], InstanceId, new Dictionary<string, string> { ["Input"] = "List<Device>?" }, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero)), json.BlockExecuteRequest);
        Add("unaddressed", new BlockExecuteRequest("reeve.demo.block", new Dictionary<string, JsonElement>(), null, InstanceId, InstanceId, [], null, null, DateTimeOffset.UnixEpoch), json.BlockExecuteRequest);
        Add("populated", new BlockExecuteResponse(blockInputs), json.BlockExecuteResponse);
        Add("empty", new BlockExecuteResponse(new Dictionary<string, JsonElement>()), json.BlockExecuteResponse);
        Add("populated", new BlockSecretRevealRequest(InstanceId, InstanceId, "Headers"), json.BlockSecretRevealRequest);
        Add("populated", new BlockSecretRevealResponse(new Dictionary<string, string> { ["Authorization"] = "plain" }), json.BlockSecretRevealResponse);
        Add("unchanged", new BlockSecretRevealResponse(null), json.BlockSecretRevealResponse);
        Add("populated", new TriggerArmRequest("reeve.demo.trigger", InstanceId, new Dictionary<string, string> { ["host"] = "x" }), json.TriggerArmRequest);
        Add("unconfigured", new TriggerArmRequest("reeve.demo.trigger", InstanceId, new Dictionary<string, string>()), json.TriggerArmRequest);
        Add("populated", new TriggerFireRequest(InstanceId, "event:cam|obs:1", blockInputs), json.TriggerFireRequest);
        Add("bare", new TriggerFireRequest(InstanceId, null, null), json.TriggerFireRequest);
        Add("populated", new AlertActivateRequest("Demo.AlertSubscriber"), json.AlertActivateRequest);
        Add("populated", new AlertDeliveryRequest(new RepairsIssueRaisedEvent(InstanceId, InstanceId, "code", "Warning", "message", "hint", "flow", At)), json.AlertDeliveryRequest);
        Add("minimal", new AlertDeliveryRequest(new RepairsIssueRaisedEvent(InstanceId, InstanceId, "code", "Info", "message", null, null, At)), json.AlertDeliveryRequest);
        var metricTags = new[] { new MetricTag("room", JsonElement.Parse("\"kitchen\"")), new MetricTag("count", JsonElement.Parse("3")) };
        Add("populated", new MetricTag("room", JsonElement.Parse("\"kitchen\"")), json.MetricTag);
        Add("null-value", new MetricTag("room", JsonElement.Parse("null")), json.MetricTag);
        Add("populated", new MetricMeter(1, "Reeve.Plugins.Demo", "1.2.3", metricTags), json.MetricMeter);
        Add("unversioned", new MetricMeter(2, "Reeve.Plugins.Demo", null, []), json.MetricMeter);
        Add("populated", new MetricInstrument(1, 1, "demo.latency", MetricInstrumentKind.Histogram, false, "s", "Latency", metricTags, [0.1, 0.5]), json.MetricInstrument);
        Add("minimal", new MetricInstrument(2, 1, "demo.count", MetricInstrumentKind.ObservableUpDownCounter, true, null, null, [], null), json.MetricInstrument);
        Add("populated", new MetricPoint(1, metricTags, 0.25), json.MetricPoint);
        Add("populated", new MetricSample(metricTags, 3), json.MetricSample);
        Add("populated", new MetricObservation(2, [new MetricSample(metricTags, 3)]), json.MetricObservation);
        Add("empty", new MetricObservation(2, []), json.MetricObservation);
        Add("populated", new MetricsReport([new MetricMeter(1, "Reeve.Plugins.Demo", null, metricTags)], [new MetricInstrument(1, 1, "demo.count", MetricInstrumentKind.Counter, true, null, null, [], null)], [new MetricPoint(1, metricTags, 2)], [new MetricObservation(2, [])], [3], 1, Guid.Parse("00000000-0000-0000-0000-000000000007")), json.MetricsReport);
        Add("empty", new MetricsReport([], [], [], [], [], 0, Guid.Empty), json.MetricsReport);
        return entries;
    }
}
