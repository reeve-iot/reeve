using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

internal static class FlowAnswerValue
{
    public static string? AsString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };
}
