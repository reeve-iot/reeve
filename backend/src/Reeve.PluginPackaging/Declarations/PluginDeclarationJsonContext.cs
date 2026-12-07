using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace Reeve.PluginPackaging.Declarations;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(StrictStringEnumConverter<PluginCategory>), typeof(StrictStringEnumConverter<PluginConfigFieldType>)])]
[JsonSerializable(typeof(PluginDeclaration))]
public sealed partial class PluginDeclarationJsonContext : JsonSerializerContext;
