using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class PoolContractJson
{
    private const string Reflection = "The HTTP API contract DTOs are serialized with reflection-based System.Text.Json.";

    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);

    [RequiresUnreferencedCode(Reflection)]
    [RequiresDynamicCode(Reflection)]
    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    [RequiresUnreferencedCode(Reflection)]
    [RequiresDynamicCode(Reflection)]
    public static T FromElement<T>(JsonElement element)
    {
        try
        {
            var value = element.Deserialize<T>(Options);
            if (value is not null)
            {
                return value;
            }
        }
        catch (JsonException)
        {
        }

        throw new PoolCallException(PluginCallCodes.ValueNotCarried, $"The value does not bind to {typeof(T).Name}.");
    }
}
