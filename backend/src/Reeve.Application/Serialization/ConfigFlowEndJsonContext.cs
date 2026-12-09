using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Serialization;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, Converters = [typeof(JsonStringEnumConverter<ConfigFlowEndReason>)])]
[JsonSerializable(typeof(ConfigFlowEndEnvelope))]
internal sealed partial class ConfigFlowEndJsonContext : JsonSerializerContext;
