using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed record NodeErrorNote(
    [property: JsonPropertyName("type")] string ExceptionType,
    [property: JsonPropertyName("policy")] string Policy,
    [property: JsonPropertyName("caughtBy")] string? CaughtBy)
{
    public static NodeErrorNote Read(Guid executionId, string errorJson) =>
        JsonSerializer.Deserialize<NodeErrorNote>(errorJson)
        ?? throw new InvalidOperationException($"Run {executionId} recorded an empty error note for a node.");
}
