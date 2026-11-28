using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

internal sealed record PluginHolderCall(string Verb, string? DeviceSourceId, DeviceCommand? Command, string? CommandName, string? PayloadJson)
{
    public const string DeviceCommandVerb = "device-command";
    public const string RawDeviceCommandVerb = "raw-device-command";
    public const string ResyncVerb = "resync";

    public static PluginHolderCall Typed(string deviceSourceId, DeviceCommand command) =>
        new(DeviceCommandVerb, deviceSourceId, command, null, null);

    public static PluginHolderCall Raw(string deviceSourceId, string commandName, string payloadJson) =>
        new(RawDeviceCommandVerb, deviceSourceId, null, commandName, payloadJson);

    public static PluginHolderCall Resync() => new(ResyncVerb, null, null, null, null);

    public Task InvokeAsync(IInputPlugin plugin, CancellationToken cancellationToken) => Verb switch
    {
        DeviceCommandVerb => plugin.SendDeviceCommandAsync(DeviceSourceId!, Command!, cancellationToken),
        RawDeviceCommandVerb => plugin.SendDeviceCommandAsync(DeviceSourceId!, CommandName!, PayloadJson!, cancellationToken),
        ResyncVerb => plugin.TriggerResyncAsync(cancellationToken),
        _ => throw new InvalidOperationException($"Unknown holder call verb '{Verb}'."),
    };
}

internal sealed record PluginHolderCallRequest(
    string PluginTypeId,
    Guid InstanceId,
    string ResourceId,
    string Verb,
    string? DeviceSourceId,
    DeviceCommand? Command,
    string? CommandName,
    string? PayloadJson);

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PluginHolderCallRequest))]
internal sealed partial class PluginHolderCallJsonContext : JsonSerializerContext;

internal static class PluginHolderCallWire
{
    public const string Kind = "plugin.holder-call";

    public const string Ok = "ok";

    public const string NotHolder = "not-holder";

    public const string Unreadable = "unreadable";

    public const string FailedPrefix = "failed:";

    public static string Write(string pluginTypeId, Guid instanceId, string resourceId, PluginHolderCall call) =>
        JsonSerializer.Serialize(
            new PluginHolderCallRequest(
                pluginTypeId, instanceId, resourceId, call.Verb, call.DeviceSourceId, call.Command, call.CommandName, call.PayloadJson),
            PluginHolderCallJsonContext.Default.PluginHolderCallRequest);

    public static (PluginHolderCallRequest Request, PluginHolderCall Call) Read(string payload)
    {
        var request = JsonSerializer.Deserialize(payload, PluginHolderCallJsonContext.Default.PluginHolderCallRequest)
            ?? throw new JsonException("A holder call carried no request.");
        var call = request.Verb switch
        {
            PluginHolderCall.DeviceCommandVerb => PluginHolderCall.Typed(Require(request.DeviceSourceId), Known(request.Command)),
            PluginHolderCall.RawDeviceCommandVerb => PluginHolderCall.Raw(
                Require(request.DeviceSourceId), Require(request.CommandName), Require(request.PayloadJson)),
            PluginHolderCall.ResyncVerb => PluginHolderCall.Resync(),
            _ => throw new JsonException($"Unknown holder call verb '{request.Verb}'."),
        };
        return (Require(request), call);
    }

    public static string Failed(string reasonCode) => FailedPrefix + reasonCode;

    private static DeviceCommand Known(DeviceCommand? command)
    {
        if (command is null || command.Values is null || !Enum.IsDefined(command.DeviceType))
            throw new JsonException("A holder call carried no device command this build knows.");
        foreach (var value in command.Values)
        {
            if (value is null || !Enum.IsDefined(value.Kind) || value.ColorValue is { } color && !Enum.IsDefined(color.Model))
                throw new JsonException("A holder call carried a device command value this build does not know.");
        }

        return command;
    }

    private static string Require(string? value) => value ?? throw new JsonException("A holder call is missing a field.");

    private static PluginHolderCallRequest Require(PluginHolderCallRequest request) =>
        string.IsNullOrEmpty(request.PluginTypeId) || string.IsNullOrEmpty(request.ResourceId) || request.InstanceId == Guid.Empty
            ? throw new JsonException("A holder call does not name its plugin instance and resource.")
            : request;
}
