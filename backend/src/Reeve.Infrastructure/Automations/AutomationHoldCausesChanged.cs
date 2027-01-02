namespace Reeve.Infrastructure.Automations;

internal sealed record AutomationHoldCausesChanged(IReadOnlyList<Guid> AutomationIds);
