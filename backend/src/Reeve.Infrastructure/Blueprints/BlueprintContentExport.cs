using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Reeve.Application.Blueprints;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintContentExport
{
    private static readonly string[] BlueprintMembers = ["id", "author", "tags", "version", "inputs", "changelog"];

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(WorkflowExportFiles.IgnoreRemovedMembers),
    };

    private static readonly string[] ExportMembers = Options.GetTypeInfo<WorkflowExportDto>().Properties.Select(property => property.Name).ToArray();

    internal static IReadOnlyList<string> AcceptedMembers { get; } = [.. BlueprintMembers, .. ExportMembers];

    internal static WorkflowExportDto? Read(string contentJson, string blueprintId)
    {
        if (JsonNode.Parse(contentJson) is not JsonObject content)
            throw new JsonException("The blueprint content is not a JSON object.");

        foreach (var member in content.Select(pair => pair.Key).ToList())
        {
            if (BlueprintMembers.Contains(member, StringComparer.OrdinalIgnoreCase))
                content.Remove(member);
            else if (!ExportMembers.Contains(member, StringComparer.OrdinalIgnoreCase))
                throw new BlueprintContentMemberUnknownException(blueprintId, member);
        }

        return content.Deserialize<WorkflowExportDto>(Options);
    }
}
