using System.Text.Json;
using Reeve.Application.Serialization;

namespace Reeve.Application.Blueprints;

internal static class BlueprintJsonValue
{
    public static JsonElement ToElement(object value) =>
        JsonSerializer.SerializeToElement(value, ApplicationJsonContext.Default.Object);

    public static string ToJson(object value) =>
        JsonSerializer.Serialize(value, ApplicationJsonContext.Default.Object);
}
