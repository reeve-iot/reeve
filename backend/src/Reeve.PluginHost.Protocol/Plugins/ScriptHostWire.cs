using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class ScriptHostTargets
{
    public const string DevicesControl = "host.script.devices.control";
    public const string DevicesRawProperties = "host.script.devices.raw-properties";
    public const string DevicesGet = "host.script.devices.get";
    public const string DevicesList = "host.script.devices.list";
    public const string DevicesMany = "host.script.devices.many";
    public const string DevicesHistory = "host.script.devices.history";
    public const string ScenesActivate = "host.script.scenes.activate";
    public const string ScenesList = "host.script.scenes.list";
    public const string ScenesGet = "host.script.scenes.get";
    public const string WorkflowsList = "host.script.workflows.list";
    public const string WorkflowsGet = "host.script.workflows.get";
    public const string WorkflowsTrigger = "host.script.workflows.trigger";
    public const string HelpersGet = "host.script.helpers.get";
    public const string HelpersList = "host.script.helpers.list";
    public const string HelpersSet = "host.script.helpers.set";
    public const string HelpersIncrement = "host.script.helpers.increment";
    public const string Notify = "host.script.notify";
    public const string RoomsList = "host.script.rooms.list";
    public const string HomeGet = "host.script.home.get";
}

public static class ScriptHostCodes
{
    public const string NoRunContext = "script_host_no_run_context";
}

public sealed record ScriptSubjectRequest(Guid SubjectId);

public sealed record ScriptIdRequest(Guid SubjectId, Guid Id);

public sealed record ScriptDevicesRequest(Guid SubjectId, IReadOnlyList<Guid> DeviceIds);

public sealed record ScriptDeviceCommandRequest(Guid SubjectId, Guid DeviceId, JsonElement Command)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", DeviceId = ").Append(DeviceId).Append(", Command = ***");
        return true;
    }
}

public sealed record ScriptRawPropertiesRequest(Guid SubjectId, Guid DeviceId, IReadOnlyDictionary<string, JsonElement> Properties)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", DeviceId = ").Append(DeviceId)
            .Append(", Properties = [").Append(string.Join(", ", Properties.Keys)).Append(']');
        return true;
    }
}

public sealed record ScriptHistoryRequest(Guid SubjectId, Guid DeviceId, JsonElement Filter)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", DeviceId = ").Append(DeviceId).Append(", Filter = ***");
        return true;
    }
}

public sealed record ScriptHelpersRequest(Guid SubjectId, Guid? AttachedToLogicalDeviceId);

public sealed record ScriptHelperSetRequest(Guid SubjectId, Guid HelperId, string ValueJson)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", HelperId = ").Append(HelperId).Append(", ValueJson = ***");
        return true;
    }
}

public sealed record ScriptHelperIncrementRequest(Guid SubjectId, Guid HelperId, long Delta)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", HelperId = ").Append(HelperId).Append(", Delta = ***");
        return true;
    }
}

public sealed record ScriptNotifyRequest(Guid SubjectId, string Title, string Message, string? Level, Guid? UserId)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId)
            .Append(", Title = ***, Message = ***, Level = ").Append(Level)
            .Append(", UserId = ").Append(UserId?.ToString() ?? "null");
        return true;
    }
}

public sealed record ScriptTriggerRequest(Guid SubjectId, Guid WorkflowId, IReadOnlyDictionary<string, JsonElement>? Inputs)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", WorkflowId = ").Append(WorkflowId)
            .Append(", Inputs = ").Append(Inputs is null ? "null" : "[" + string.Join(", ", Inputs.Keys) + "]");
        return true;
    }
}

public sealed record ScriptValueResponse(JsonElement? Value)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Value = ").Append(Value is null ? "null" : "***");
        return true;
    }
}

public sealed record ScriptTriggerResponse(
    IReadOnlyDictionary<string, JsonElement>? Outputs,
    ScriptStartRefusal? Refused,
    ScriptParkedRun? Parked)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Outputs = ").Append(Outputs is null ? "null" : "[" + string.Join(", ", Outputs.Keys) + "]")
            .Append(", Refused = ").Append(Refused?.ToString() ?? "null")
            .Append(", Parked = ").Append(Parked?.ToString() ?? "null");
        return true;
    }
}

public sealed record ScriptStartRefusal(Guid WorkflowId, WorkflowStartRefusalReason Reason, string Message, ScriptRefusedVersion? Version)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("WorkflowId = ").Append(WorkflowId).Append(", Reason = ").Append(Reason)
            .Append(", Message = ***, Version = ").Append(Version?.ToString() ?? "null");
        return true;
    }
}

public sealed record ScriptRefusedVersion(Guid WorkflowId, Guid VersionId, JsonElement Problems)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("WorkflowId = ").Append(WorkflowId).Append(", VersionId = ").Append(VersionId).Append(", Problems = ***");
        return true;
    }
}

public sealed record ScriptParkedRun(Guid WorkflowId, Guid ExecutionId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(StrictStringEnumConverter<WorkflowStartRefusalReason>)])]
[JsonSerializable(typeof(ScriptSubjectRequest))]
[JsonSerializable(typeof(ScriptIdRequest))]
[JsonSerializable(typeof(ScriptDevicesRequest))]
[JsonSerializable(typeof(ScriptDeviceCommandRequest))]
[JsonSerializable(typeof(ScriptRawPropertiesRequest))]
[JsonSerializable(typeof(ScriptHistoryRequest))]
[JsonSerializable(typeof(ScriptHelpersRequest))]
[JsonSerializable(typeof(ScriptHelperSetRequest))]
[JsonSerializable(typeof(ScriptHelperIncrementRequest))]
[JsonSerializable(typeof(ScriptNotifyRequest))]
[JsonSerializable(typeof(ScriptTriggerRequest))]
[JsonSerializable(typeof(ScriptValueResponse))]
[JsonSerializable(typeof(ScriptTriggerResponse))]
public sealed partial class PoolScriptJson : JsonSerializerContext;
