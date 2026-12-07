using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Contracts.Serialization;

/// <summary>Codifies the existing <see cref="JsonSerializerDefaults.Web"/> behavior as one shared
/// instance — it does not change it, so swapping it in for a Web-configured options instance is behavior-preserving.</summary>
public static class JsonSerializerOptionsDefaults
{
    /// <summary>Equivalent to <c>new JsonSerializerOptions(JsonSerializerDefaults.Web)</c> with canonical
    /// properties pinned explicitly. Do not mutate — meant to be shared.</summary>
    public static JsonSerializerOptions CanonicalWire { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
