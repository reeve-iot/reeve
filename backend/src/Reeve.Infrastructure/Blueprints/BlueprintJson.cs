using System.Text.Json;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintJson
{
    public static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };
}
