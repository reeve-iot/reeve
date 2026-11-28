using System.Text;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Execution;
using ReeveImportValidation = Reeve.Contracts.WorkflowImportValidationResult;

namespace Reeve.Infrastructure.Automations;

public sealed record WorkflowImportMigrated(
    string DefinitionJson,
    string? InputParametersJson,
    string? OutputParametersJson,
    IReadOnlyList<string> MissingBlockTypeIds,
    IReadOnlyList<string> MissingWorkflowIds,
    IReadOnlyList<string> UnmappedDeviceIds,
    IReadOnlyList<string> UnmappedRoomIds);

public sealed class WorkflowImportMigration(IWorkflowCatalog catalog)
{
    public async Task<WorkflowImportMigrated> MigrateAsync(
        string? definitionJson, string? inputParametersJson, string? outputParametersJson,
        IReadOnlyDictionary<string, string>? deviceMapping, IReadOnlyDictionary<string, string>? roomMapping,
        CancellationToken cancellationToken)
    {
        WorkflowService.EnsureImportWellFormed(definitionJson, inputParametersJson, outputParametersJson);

        var received = await catalog.ValidateWorkflowImportAsync(
            definitionJson, inputParametersJson, outputParametersJson, cancellationToken).ConfigureAwait(false);

        var references = ReeveImportValidation.From(received);
        var literalDevices = PropertyLiterals.Read(received.DefinitionJson).Select(literal => literal.Target.DeviceId.ToString("D"));
        var unmappedDevices = references.DeviceReferenceIds.Concat(literalDevices)
            .Distinct(StringComparer.Ordinal)
            .Where(id => deviceMapping is null || !deviceMapping.ContainsKey(id))
            .ToArray();
        var unmappedRooms = references.RoomReferenceIds
            .Where(id => roomMapping is null || !roomMapping.ContainsKey(id))
            .ToArray();

        var mapped = await catalog.ValidateWorkflowImportAsync(
            ApplyIdMapping(received.DefinitionJson, deviceMapping, roomMapping),
            ApplyIdMapping(received.InputParametersJson, deviceMapping, roomMapping),
            ApplyIdMapping(received.OutputParametersJson, deviceMapping, roomMapping),
            cancellationToken).ConfigureAwait(false);

        return new WorkflowImportMigrated(
            mapped.DefinitionJson, mapped.InputParametersJson, mapped.OutputParametersJson,
            [.. mapped.MissingBlockTypeIds], [.. mapped.MissingWorkflowIds], unmappedDevices, unmappedRooms);
    }

    internal static string? ApplyIdMapping(
        string? json, IReadOnlyDictionary<string, string>? deviceMapping, IReadOnlyDictionary<string, string>? roomMapping)
    {
        if (json is null || ((deviceMapping is null || deviceMapping.Count == 0) && (roomMapping is null || roomMapping.Count == 0)))
            return json;

        var text = new StringBuilder(json);
        foreach (var (oldId, newId) in deviceMapping ?? new Dictionary<string, string>())
            text.Replace(oldId, newId);
        foreach (var (oldId, newId) in roomMapping ?? new Dictionary<string, string>())
            text.Replace(oldId, newId);
        return text.ToString();
    }
}
