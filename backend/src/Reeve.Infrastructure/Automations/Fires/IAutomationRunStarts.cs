using System.Text;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Fires;

public interface IAutomationRunStarts
{
    Task<WorkflowAdmissionDecision> StartAsync(AutomationRunStart start, CancellationToken cancellationToken);
}

public sealed record AutomationRunStart(
    Guid WorkflowId,
    Guid AutomationId,
    Guid TriggerId,
    DateTimeOffset OccurredAtUtc,
    IReadOnlyDictionary<string, object?>? Payload,
    string? InputParametersJson,
    bool RecordLogEntries,
    string? DroppedKeys)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("WorkflowId = ").Append(WorkflowId)
            .Append(", AutomationId = ").Append(AutomationId)
            .Append(", TriggerId = ").Append(TriggerId)
            .Append(", OccurredAtUtc = ").Append(OccurredAtUtc)
            .Append(", Payload = ").Append(Payload is null ? "null" : "***")
            .Append(", InputParametersJson = ").Append(InputParametersJson is null ? "null" : "***")
            .Append(", RecordLogEntries = ").Append(RecordLogEntries);
        return true;
    }
}
