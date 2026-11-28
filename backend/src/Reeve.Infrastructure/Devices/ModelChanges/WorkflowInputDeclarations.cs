using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelChanges;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class WorkflowInputDeclarations(WorkflowDbContext workflowDb) : IWorkflowInputDeclarations
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> PropertyParametersAsync(
        IReadOnlyCollection<Guid> workflowIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, IReadOnlySet<string>>();
        if (workflowIds.Count == 0) return result;
#pragma warning disable CS8602 // The navigation is null-checked in the projection, which EF translates as written.
        var published = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflowIds.Contains(workflow.Id))
            .Select(workflow => new { workflow.Id, Json = workflow.CurrentVersion != null ? workflow.CurrentVersion.InputParametersJson : null })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CS8602
        foreach (var workflow in published) result[workflow.Id] = PropertyParameters(workflow.Json);
        return result;
    }

    internal static IReadOnlySet<string> PropertyParameters(string? declarationsJson)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(declarationsJson)) return names;
        try
        {
            using var document = JsonDocument.Parse(declarationsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return names;
            foreach (var item in document.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && Text(item, "name") is { Length: > 0 } name
                    && Text(item, "type") is { } type && PropertyTargets.TryReadArgument(type, out _))
                    names.Add(name);
        }
        catch (JsonException)
        {
            names.Clear();
        }
        return names;
    }

    private static string? Text(JsonElement item, string property) =>
        item.EnumerateObject().FirstOrDefault(candidate => candidate.Name.Equals(property, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } found
            ? found.Value.GetString() : null;
}
