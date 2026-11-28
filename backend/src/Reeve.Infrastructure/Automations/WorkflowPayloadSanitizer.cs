using System.Text.Json.Nodes;
using System.Text.Json;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations;

public static class WorkflowPayloadSanitizer
{
    public static JsonObject Sanitize(IReadOnlyDictionary<string, object?>? payload, int maxValueBytes) =>
        payload is null ? new JsonObject() : PayloadSanitizer.SanitizeToObject(payload, maxValueBytes) ?? new JsonObject();

    public static string SanitizeJsonObject(string? json, int maxValueBytes)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(json ?? "{}");
            return Sanitize(values, maxValueBytes).ToJsonString();
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    public static string SanitizeText(string? value, int maxValueBytes)
        => Sanitize(new Dictionary<string, object?> { ["value"] = value }, maxValueBytes)["value"]?.GetValue<string>() ?? string.Empty;
}
