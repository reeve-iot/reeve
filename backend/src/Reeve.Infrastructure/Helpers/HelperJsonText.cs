using System.Text.Json;

namespace Reeve.Infrastructure.Helpers;

internal static class HelperJsonText
{
    internal static string Write(object? value) => value switch
    {
        null => "null",
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "null",
        JsonElement element => element.GetRawText(),
        bool flag => flag ? "true" : "false",
        double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        long whole => whole.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(value),
    };
}
