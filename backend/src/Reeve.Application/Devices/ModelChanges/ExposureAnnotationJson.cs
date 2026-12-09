using System.Text.Json;
using Reeve.Application.Serialization;

namespace Reeve.Application.Devices.ModelChanges;

public static class ExposureAnnotationJson
{
    public static string? Serialize(ExposureAnnotation annotation) =>
        annotation.Entries.Count == 0 ? null : JsonSerializer.Serialize(annotation, ExposureAnnotationJsonContext.Default.ExposureAnnotation);

    public static ExposureAnnotation Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ExposureAnnotation.Empty;
        try { return JsonSerializer.Deserialize(json, ExposureAnnotationJsonContext.Default.ExposureAnnotation) ?? ExposureAnnotation.Empty; }
        catch (JsonException) { return ExposureAnnotation.Empty; }
    }
}
