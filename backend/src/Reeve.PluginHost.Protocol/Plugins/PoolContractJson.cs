using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Scenes;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, Converters = [typeof(PoolBase64UrlBytesConverter), typeof(StrictStringEnumConverter<DeviceType>), typeof(StrictStringEnumConverter<CapabilityKind>)])]
[JsonSerializable(typeof(DeviceSummary))]
[JsonSerializable(typeof(DeviceDetail))]
[JsonSerializable(typeof(DeviceCommandResult))]
[JsonSerializable(typeof(CanonicalDeviceCommandRequest))]
[JsonSerializable(typeof(SceneSummary))]
[JsonSerializable(typeof(IReadOnlyCollection<DeviceSummary>))]
[JsonSerializable(typeof(IReadOnlyCollection<DeviceDetail>))]
[JsonSerializable(typeof(IReadOnlyCollection<SceneSummary>))]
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
