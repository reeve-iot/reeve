using System.Text.Json.Serialization;
using Reeve.Domain.Authorization;

namespace Reeve.Domain.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(PatScopeDto))]
internal sealed partial class PatScopeJsonContext : JsonSerializerContext;
