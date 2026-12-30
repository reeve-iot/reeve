using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowRunGrant")]
public sealed record WorkflowRunGrant(
    [property: Id(0)] Guid ExecutionId,
    [property: Id(1)] Guid WorkflowId,
    [property: Id(2)] MachineRunState State,
    [property: Id(3)] MachineRunParkedKind? ParkedKind,
    [property: Id(4)] MachineRunOutcome? Outcome,
    [property: Id(5)] long Revision,
    [property: Id(6)] long WaitSequence,
    [property: Id(7)] long AdmissionOrder,
    [property: Id(8)] Guid OwnerUserId,
    [property: Id(9)] Guid? AutomationId,
    [property: Id(10)] WorkflowStartKind StartKind,
    [property: Id(11)] WorkflowTraceMode TraceMode,
    [property: Id(12)] bool RecordLogEntries,
    [property: Id(13)] DateTimeOffset AdmittedAt,
    [property: Id(14)] DateTimeOffset? GrantedAt,
    [property: Id(15)] DateTimeOffset? FinishedAt,
    [property: Id(16)] DateTimeOffset UpdatedAt,
    [property: Id(17)] Guid? RootVersionId,
    [property: Id(18)] byte[] Image,
    [property: Id(19)] string HistoryCursorJson)
{
    public static WorkflowRunGrant Of(MachineRunSnapshot snapshot)
    {
        var row = snapshot.Row;
        return new WorkflowRunGrant(
            row.ExecutionId, row.WorkflowId, row.State, row.ParkedKind, row.Outcome, row.Revision, row.WaitSequence, row.AdmissionOrder,
            row.OwnerUserId, row.AutomationId, row.StartKind, row.TraceMode, row.RecordLogEntries, row.AdmittedAt, row.GrantedAt,
            row.FinishedAt, row.UpdatedAt, row.RootVersionId, snapshot.Image, snapshot.HistoryCursorJson);
    }

    public MachineRunSnapshot ToSnapshot() => new(
        new MachineRunRow(
            ExecutionId, WorkflowId, State, ParkedKind, Outcome, Revision, WaitSequence, AdmissionOrder, OwnerUserId, AutomationId,
            StartKind, TraceMode, RecordLogEntries, AdmittedAt, GrantedAt, FinishedAt)
        {
            UpdatedAt = UpdatedAt,
            RootVersionId = RootVersionId,
        },
        Image,
        HistoryCursorJson);
}

internal static class WorkflowRunGrantMark
{
    private const string Key = "reeve.workflow.grant";

    private const int LargestImage = 64 * 1024;

    public static bool Carries(byte[] image) => image.Length <= LargestImage;

    public static void Set(Serializer<WorkflowRunGrant> serializer, MachineRunSnapshot? granted)
    {
        if (granted is not null && Carries(granted.Image))
        {
            RequestContext.Set(Key, serializer.SerializeToArray(WorkflowRunGrant.Of(granted)));
            return;
        }

        Remove();
    }

    public static MachineRunSnapshot? Take(Serializer<WorkflowRunGrant> serializer)
    {
        var carried = RequestContext.Get(Key) as byte[];
        Remove();
        return carried is null ? null : serializer.Deserialize(carried)?.ToSnapshot();
    }

    public static void Remove() => RequestContext.Remove(Key);
}
