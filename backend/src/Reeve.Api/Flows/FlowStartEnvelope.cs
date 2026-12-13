using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.Api.Flows;

public sealed record FlowStartEnvelope<TStart>(Guid UserId, TStart Start, Guid? PatTokenId = null);

[JsonConverter(typeof(JsonStringEnumConverter<ConfigFlowStartKind>))]
public enum ConfigFlowStartKind
{
    Configuration,
    Options,
    Action,
}

public sealed record ConfigFlowStartCall(ConfigFlowStartKind Kind, string? PluginTypeId, Guid? InstanceId, string? ActionId)
{
    public static ConfigFlowStartCall Configuration(string pluginTypeId) => new(ConfigFlowStartKind.Configuration, pluginTypeId, null, null);

    public static ConfigFlowStartCall Options(Guid instanceId) => new(ConfigFlowStartKind.Options, null, instanceId, null);

    public static ConfigFlowStartCall Action(Guid instanceId, string actionId) => new(ConfigFlowStartKind.Action, null, instanceId, actionId);
}

public sealed record RepairFlowStartCall(Guid AlertId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(FlowStartEnvelope<ConfigFlowStartCall>))]
[JsonSerializable(typeof(FlowStartEnvelope<RepairFlowStartCall>))]
internal sealed partial class FlowStartJsonContext : JsonSerializerContext
{
    internal static JsonTypeInfo<FlowStartEnvelope<ConfigFlowStartCall>> Config => Default.FlowStartEnvelopeConfigFlowStartCall;

    internal static JsonTypeInfo<FlowStartEnvelope<RepairFlowStartCall>> Repair => Default.FlowStartEnvelopeRepairFlowStartCall;
}
