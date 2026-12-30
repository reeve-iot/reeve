using Orleans;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowRunStart")]
public sealed record WorkflowRunStart(
    [property: Id(0)] Guid ExecutionId,
    [property: Id(1)] byte[] Image,
    [property: Id(2)] string HistoryCursorJson,
    [property: Id(3)] Guid OwnerUserId,
    [property: Id(4)] Guid? AutomationId,
    [property: Id(5)] WorkflowStartKind StartKind,
    [property: Id(6)] WorkflowTraceMode TraceMode,
    [property: Id(7)] bool RecordLogEntries,
    [property: Id(8)] DateTimeOffset AdmittedAt,
    [property: Id(9)] IReadOnlyList<WorkflowRunPin> Pins,
    [property: Id(10)] bool Debugged,
    [property: Id(11)] bool Awaited = false)
{
    public static WorkflowRunStart Of(MachineRunAdmission admission, bool debugged, bool awaited = false) => new(
        admission.ExecutionId, admission.Image, admission.HistoryCursorJson, admission.OwnerUserId, admission.AutomationId,
        admission.StartKind, admission.TraceMode, admission.RecordLogEntries, admission.AdmittedAt,
        [.. admission.PinnedVersions.Select(pin => new WorkflowRunPin(pin.WorkflowId, pin.VersionId))], debugged, awaited);

    public MachineRunAdmission AdmissionTo(Guid workflowId) => new(
        ExecutionId, workflowId, Image, HistoryCursorJson, OwnerUserId, AutomationId, StartKind, TraceMode, RecordLogEntries,
        AdmittedAt, [.. Pins.Select(pin => new MachineRunPin(pin.WorkflowId, pin.VersionId))]);
}

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowRunPin")]
public readonly record struct WorkflowRunPin(
    [property: Id(0)] Guid WorkflowId,
    [property: Id(1)] Guid VersionId);
