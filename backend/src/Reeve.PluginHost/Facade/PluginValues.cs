using System.Text.Json;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal static class PluginValues
{
    public static JsonElement ToElement(object? value)
    {
        try
        {
            return JsonSerializer.SerializeToElement(value, value?.GetType() ?? typeof(object), JsonSerializerOptions.Web);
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
            return JsonSerializer.SerializeToElement(value, typeof(TValue), JsonSerializerOptions.Web);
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
            return element.Deserialize<TValue>(JsonSerializerOptions.Web);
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
}
