using Reeve.Domain.Entities;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Automations;

internal sealed record TriggerChange(string Action, Guid TriggerId, string TriggerTypeId);

internal sealed class AutomationAuditTrail(IAuditWriter auditWriter)
{
    internal const string TriggerAdded = "automation.trigger.added";
    internal const string TriggerUpdated = "automation.trigger.updated";
    internal const string TriggerRemoved = "automation.trigger.removed";

    private const string AutomationEntityType = "Automation";
    private const string AutomationTriggerEntityType = "AutomationTrigger";

    public async Task CreatedAsync(Guid userId, Automation automation, IEnumerable<AutomationTrigger> triggers, CancellationToken cancellationToken)
    {
        await WriteAutomationAsync(userId, "automation.created", automation, cancellationToken).ConfigureAwait(false);
        foreach (var trigger in triggers)
            await TriggerAsync(userId, TriggerAdded, automation.Id, trigger.Id, trigger.TriggerTypeId, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatedAsync(Guid userId, Automation automation, IEnumerable<TriggerChange> changes, CancellationToken cancellationToken)
    {
        await WriteAutomationAsync(userId, "automation.updated", automation, cancellationToken).ConfigureAwait(false);
        foreach (var change in changes)
            await TriggerAsync(userId, change.Action, automation.Id, change.TriggerId, change.TriggerTypeId, cancellationToken).ConfigureAwait(false);
    }

    public Task DeletedAsync(Guid userId, Automation automation, CancellationToken cancellationToken) =>
        WriteAutomationAsync(userId, "automation.deleted", automation, cancellationToken);

    public Task EnabledChangedAsync(Guid userId, Guid automationId, bool isEnabled, CancellationToken cancellationToken) =>
        auditWriter.WriteAsync(new AuditEntry(userId, "automation.enabled_changed", AutomationEntityType, automationId, new { IsEnabled = isEnabled }), cancellationToken);

    public Task TriggerAsync(Guid userId, string action, Guid automationId, Guid triggerId, string triggerTypeId, CancellationToken cancellationToken) =>
        auditWriter.WriteAsync(new AuditEntry(userId, action, AutomationTriggerEntityType, triggerId, new { AutomationId = automationId, TriggerTypeId = triggerTypeId }), cancellationToken);

    private Task WriteAutomationAsync(Guid userId, string action, Automation automation, CancellationToken cancellationToken) =>
        auditWriter.WriteAsync(new AuditEntry(userId, action, AutomationEntityType, automation.Id, new { automation.Name }), cancellationToken);
}
