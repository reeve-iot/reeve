using ReeveWorkflow.Core.Model;

namespace Reeve.Application.Automations;

public sealed record ParkedRunJournalEnding(WorkflowExecutionStatus Status, string Reason)
{
    public static ParkedRunJournalEnding CancelledByUser { get; } =
        new(WorkflowExecutionStatus.Cancelled, "Cancelled by a user while the run was waiting.");

    public static ParkedRunJournalEnding StrandedByTimedOutWait { get; } =
        new(WorkflowExecutionStatus.TimedOut, "A wait timed out while this run's park was still landing.");

    public static ParkedRunJournalEnding AbandonedByDeadReplica { get; } =
        new(WorkflowExecutionStatus.Failed, "Abandoned by a dead replica; recovery takes the run from here.");
}
