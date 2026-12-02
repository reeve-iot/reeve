using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class PoolContractJson
{
    private const string Reflection = "The HTTP API contract DTOs are serialized with reflection-based System.Text.Json.";

    public static JsonSerializerOptions Options { get; } = CreateOptions();

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = Reflection)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = Reflection)]
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    [RequiresUnreferencedCode(Reflection)]
    [RequiresDynamicCode(Reflection)]
    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    [RequiresUnreferencedCode(Reflection)]
    [RequiresDynamicCode(Reflection)]
    public static T FromElement<T>(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Undefined)
        {
            return Bind<T>(element);
        }

        throw NotCarried<T>();
    }

    [RequiresUnreferencedCode(Reflection)]
    [RequiresDynamicCode(Reflection)]
    private static T Bind<T>(JsonElement element)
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

        throw NotCarried<T>();
    }

    private static PoolCallException NotCarried<T>() =>
        new(PluginCallCodes.ValueNotCarried, $"The value does not bind to {typeof(T).Name}.");
}
