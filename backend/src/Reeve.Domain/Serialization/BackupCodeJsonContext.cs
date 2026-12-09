using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Serialization;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(List<BackupCodeEntry>))]
[JsonSerializable(typeof(IReadOnlyList<BackupCodeEntry>))]
internal sealed partial class BackupCodeJsonContext : JsonSerializerContext;
