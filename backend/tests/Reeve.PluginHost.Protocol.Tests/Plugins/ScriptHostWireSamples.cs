using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class ScriptHostWireSamples
{
    private static readonly Guid SubjectId = Guid.Parse("4d0c2a5e-91b7-4f3a-8e26-7c1b5d9a0f34");
    private static readonly Guid Id = Guid.Parse("a3e1f7c2-5b84-4d69-9f0e-2c6b8d4a1e57");

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolScriptJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var value = JsonElement.Parse("{\"isOn\":true}");
        var problems = JsonElement.Parse("[{\"ruleId\":\"R1\",\"message\":\"m\",\"nodeId\":\"n\",\"portName\":null,\"canvasPath\":[],\"blockSource\":null}]");

        Add("populated", new ScriptSubjectRequest(SubjectId), json.ScriptSubjectRequest);
        Add("populated", new ScriptIdRequest(SubjectId, Id), json.ScriptIdRequest);
        Add("populated", new ScriptDevicesRequest(SubjectId, [Id, SubjectId]), json.ScriptDevicesRequest);
        Add("empty", new ScriptDevicesRequest(SubjectId, []), json.ScriptDevicesRequest);
        Add("populated", new ScriptDeviceCommandRequest(SubjectId, Id, value), json.ScriptDeviceCommandRequest);
        Add("populated", new ScriptRawPropertiesRequest(SubjectId, Id, new Dictionary<string, JsonElement> { ["vendor.mode"] = JsonElement.Parse("\"eco\"") }), json.ScriptRawPropertiesRequest);
        Add("populated", new ScriptHistoryRequest(SubjectId, Id, JsonElement.Parse("{\"metricName\":\"power\",\"limit\":20}")), json.ScriptHistoryRequest);
        Add("attached", new ScriptHelpersRequest(SubjectId, Id), json.ScriptHelpersRequest);
        Add("all", new ScriptHelpersRequest(SubjectId, null), json.ScriptHelpersRequest);
        Add("populated", new ScriptHelperSetRequest(SubjectId, Id, "42"), json.ScriptHelperSetRequest);
        Add("populated", new ScriptHelperIncrementRequest(SubjectId, Id, -3), json.ScriptHelperIncrementRequest);
        Add("addressed", new ScriptNotifyRequest(SubjectId, "Title", "Message", "warning", Id), json.ScriptNotifyRequest);
        Add("owner", new ScriptNotifyRequest(SubjectId, "Title", "Message", null, null), json.ScriptNotifyRequest);
        Add("populated", new ScriptTriggerRequest(SubjectId, Id, new Dictionary<string, JsonElement> { ["Level"] = JsonElement.Parse("3") }), json.ScriptTriggerRequest);
        Add("no-inputs", new ScriptTriggerRequest(SubjectId, Id, null), json.ScriptTriggerRequest);
        Add("populated", new ScriptValueResponse(value), json.ScriptValueResponse);
        Add("none", new ScriptValueResponse(null), json.ScriptValueResponse);
        Add("outputs", new ScriptTriggerResponse(new Dictionary<string, JsonElement> { ["Result"] = JsonElement.Parse("\"done\"") }, null, null), json.ScriptTriggerResponse);
        Add("refused", new ScriptTriggerResponse(null, new ScriptStartRefusal(Id, WorkflowStartRefusalReason.QueueFull, "queue full", null), null), json.ScriptTriggerResponse);
        Add("version-refused", new ScriptTriggerResponse(null, new ScriptStartRefusal(Id, WorkflowStartRefusalReason.DoesNotCompile, "does not compile", new ScriptRefusedVersion(Id, SubjectId, problems)), null), json.ScriptTriggerResponse);
        Add("parked", new ScriptTriggerResponse(null, null, new ScriptParkedRun(Id, SubjectId)), json.ScriptTriggerResponse);
        return entries;
    }
}
