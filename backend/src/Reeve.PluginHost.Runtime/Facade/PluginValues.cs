using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal static class PluginValues
{
    public static JsonSerializerOptions Options { get; set; } = PluginValueJson.Default.Options;

    public static JsonElement ToElement(object? value)
    {
        try
        {
            return JsonSerializer.SerializeToElement(value, Options.GetTypeInfo(value?.GetType() ?? typeof(object)));
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new PoolCallException(
                PluginCallCodes.ValueNotCarried,
                $"A value of type {value?.GetType().FullName} cannot be carried as JSON: {exception.Message}");
        }
    }

    public static JsonElement ToElement<TValue>(TValue value)
    {
        try
        {
            return JsonSerializer.SerializeToElement(value, InfoOf<TValue>());
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new PoolCallException(
                PluginCallCodes.ValueNotCarried,
                $"A value of type {typeof(TValue).FullName} cannot be carried as JSON: {exception.Message}");
        }
    }

    public static TValue? FromElement<TValue>(JsonElement element)
    {
        try
        {
            return element.Deserialize(InfoOf<TValue>());
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new PoolCallException(
                PluginCallCodes.ValueNotCarried,
                $"A value cannot be read as {typeof(TValue).FullName}.");
        }
    }

    public static JsonElement? ToOptionalElement(object? value) => value is null ? null : ToElement(value);

    public static IReadOnlyDictionary<string, JsonElement>? ToElements(IReadOnlyDictionary<string, object?>? values) =>
        values?.ToDictionary(pair => pair.Key, pair => ToElement(pair.Value));

    private static JsonTypeInfo<TValue> InfoOf<TValue>() => (JsonTypeInfo<TValue>)Options.GetTypeInfo(typeof(TValue));
}
