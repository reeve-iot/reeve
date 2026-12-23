using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Facade;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class PluginValueJson : JsonSerializerContext;
