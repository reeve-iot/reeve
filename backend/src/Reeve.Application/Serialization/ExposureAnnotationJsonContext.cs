using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Application.Serialization;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, Converters = [typeof(CamelCaseEnumConverter<ExposureChange>)])]
[JsonSerializable(typeof(ExposureAnnotation))]
internal sealed partial class ExposureAnnotationJsonContext : JsonSerializerContext;
