using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Household;
using Reeve.Contracts.Scenes;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, Converters = [typeof(PoolBase64UrlBytesConverter), typeof(StrictStringEnumConverter<DeviceType>), typeof(StrictStringEnumConverter<CapabilityKind>), typeof(StrictStringEnumConverter<SceneActionSkipReason>)])]
[JsonSerializable(typeof(DeviceSummary))]
[JsonSerializable(typeof(DeviceDetail))]
[JsonSerializable(typeof(DeviceCommandResult))]
[JsonSerializable(typeof(CanonicalDeviceCommandRequest))]
[JsonSerializable(typeof(SceneSummary))]
[JsonSerializable(typeof(IReadOnlyCollection<DeviceSummary>))]
[JsonSerializable(typeof(IReadOnlyCollection<DeviceDetail>))]
[JsonSerializable(typeof(IReadOnlyCollection<SceneSummary>))]
[JsonSerializable(typeof(DeviceHistory))]
[JsonSerializable(typeof(DeviceHistoryFilter))]
[JsonSerializable(typeof(SceneActivation))]
[JsonSerializable(typeof(SceneDetail))]
[JsonSerializable(typeof(IReadOnlyCollection<WorkflowSummaryResponse>))]
[JsonSerializable(typeof(WorkflowResponse))]
[JsonSerializable(typeof(ScriptHelperValue))]
[JsonSerializable(typeof(IReadOnlyList<ScriptHelperValue>))]
[JsonSerializable(typeof(IReadOnlyCollection<Room>))]
[JsonSerializable(typeof(Home))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowCompilationDiagnostic>))]
internal sealed partial class PoolContractJsonContext : JsonSerializerContext;

public static class PoolContractJson
{
    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, InfoOf<T>());

    public static T FromElement<T>(JsonElement element)
    {
        var info = InfoOf<T>();
        if (element.ValueKind != JsonValueKind.Undefined)
        {
            try
            {
                var value = element.Deserialize(info);
                if (value is not null)
                {
                    return value;
                }
            }
            catch (JsonException)
            {
            }
        }

        throw new PoolCallException(PluginCallCodes.ValueNotCarried, $"The value does not bind to {typeof(T).Name}.");
    }

    private static JsonTypeInfo<T> InfoOf<T>() =>
        PoolContractJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
        ?? throw new InvalidOperationException($"The pool contract does not carry {typeof(T).Name}.");
}
