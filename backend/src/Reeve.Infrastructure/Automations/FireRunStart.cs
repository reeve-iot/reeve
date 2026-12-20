using System.Text;

namespace Reeve.Infrastructure.Automations;

internal sealed record FireRunStart(
    Guid AutomationId,
    Guid TriggerId,
    Guid WorkflowId,
    IReadOnlyDictionary<string, object?>? Payload,
    string? InputParametersJson,
    bool RecordLogEntries,
    string? DroppedKeys)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("AutomationId = ").Append(AutomationId)
            .Append(", TriggerId = ").Append(TriggerId)
            .Append(", WorkflowId = ").Append(WorkflowId)
            .Append(", Payload = ").Append(Payload is null ? "null" : "***")
            .Append(", InputParametersJson = ").Append(InputParametersJson is null ? "null" : "***")
            .Append(", RecordLogEntries = ").Append(RecordLogEntries);
        return true;
    }
}
