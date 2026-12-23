using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Serialization;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public static class WorkflowExportFiles
{
    public static JsonSerializerOptions Wire { get; } = new(JsonSerializerOptionsDefaults.CanonicalWire)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(IgnoreRemovedMembers),
    };

    public static void IgnoreRemovedMembers(JsonTypeInfo typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        if (typeInfo.Type != typeof(WorkflowExportDto))
            return;

        var removed = typeInfo.CreateJsonPropertyInfo(typeof(JsonElement), "checkpointPolicyJson");
        removed.Set = static (_, _) => { };
        typeInfo.Properties.Add(removed);
    }
}
