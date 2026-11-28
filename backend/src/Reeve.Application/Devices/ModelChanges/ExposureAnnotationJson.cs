using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Application.Devices.ModelChanges;

public static class ExposureAnnotationJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string? Serialize(ExposureAnnotation annotation) =>
        annotation.Entries.Count == 0 ? null : JsonSerializer.Serialize(annotation, Options);

    public static ExposureAnnotation Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ExposureAnnotation.Empty;
        try { return JsonSerializer.Deserialize<ExposureAnnotation>(json, Options) ?? ExposureAnnotation.Empty; }
        catch (JsonException) { return ExposureAnnotation.Empty; }
    }
}
