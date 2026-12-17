using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed record Numbered(Guid InstanceId, int Index);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Numbered))]
internal sealed partial class EnvelopeTestJson : JsonSerializerContext
{
}
